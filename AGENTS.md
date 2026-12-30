# ScreenLink — 项目记忆（AGENTS.md）

> 这是给"以后接手这个仓库的 AI/人"看的速查表。**每次开工前先读这个**。
> 详细设计见 `docs/`：协议 `PROTOCOL.md`、服务架构 `SERVICE-ARCHITECTURE.md`、
> 编码器 `MF-ENCODER-NOTES.md`、通用化 `GENERALIZATION-PLAN.md`、
> 平板多实例 `MULTI-INSTANCE-PLAN.md`。

## 一、项目是什么

Windows 端把桌面**投到安卓平板**，平板当"第二块屏"（可触控回传）。

- `windows/ScreenLink.Windows.Core` —— 共享库：采集（ThreadedCapture/ScreenCapture）、
  编码（H264Encoder/Media）、传输（LinkSession/AdbTunnel/LanDiscovery）、
  协议（Protocol.cs）、配置（ServiceOptions/OptionsStore/SessionCatalog）
- `windows/ScreenLink.Service` —— Windows 服务（Session 0），管配置、拉代理、转发 CAD
- `windows/ScreenLink.Agent` —— 跑在**交互式会话**里的采集代理（真正干活的是它）
- `windows/ScreenLink.Windows` —— WPF 主界面（设置 + 日志 + 托盘）
- `windows/MfTest` —— 诊断工具集（协议 dump、编码器探针、截屏、内存测试…）
- `windows/ScreenLink.VirtualHid` —— 旧的内核态 KMDF 虚拟 HID 驱动（**已弃用**，见下）
- `windows/ScreenLink.VirtualHidUmdf` —— 虚拟 HID 驱动（**UMDF2 HID miniport，已跑通**，
  走 `MsHidUmdf.sys`；旧的 VHF 路线已废弃，见第五节）
- `android/` —— 平板端（Kotlin，协议在 `protocol/Protocol.kt`）

## 二、构建 / 测试 / 部署

```powershell
# Windows（Release）
cd D:\Screen\windows
dotnet build ScreenLink.Windows\ScreenLink.Windows.csproj -c Release
# ⚠️ 别用 PublishSingleFile：三个 exe 会各拷一份 Core.dll，体积翻倍还没更快
dotnet publish ScreenLink.Windows\ScreenLink.Windows.csproj -c Release -r win-x64 `
  --self-contained false -p:PublishSingleFile=false -o ..\UP\Windows

# Android
cd D:\Screen\android
.\gradlew.bat :app:testDebugUnitTest --offline     # 53 个测试
.\gradlew.bat :app:assembleDebug --offline
adb install -r app\build\outputs\apk\debug\app-debug.apk

# 部署（必须先停服务，否则 exe 被占用）
Stop-Service ScreenLink -Force
Get-Process ScreenLink, ScreenLink.Agent, ScreenLink.Service | Stop-Process -Force
Copy-Item "D:\Screen\UP\Windows\*" "C:\Program Files\ScreenLink\" -Recurse -Force
Start-Service ScreenLink
```

**一键出成品**（Windows + Android 都发到 `UP\`，见下节）：

```powershell
powershell -ExecutionPolicy Bypass -File tools\build-up.ps1
```

Android 装机：`D:\Screen\tools\platform-tools\adb.exe`，设备 `30481af8`
（Xiaomi Pad 6S Pro 12.4）。平板端截图：`adb shell screencap -p /sdcard/x.png` + `adb pull`。

## 二之二、产品安装器（Inno Setup）

```powershell
# 产出真正的安装包 installer\output\ScreenLink-Setup-1.0.0.exe（约 20 MB）
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Rid win-arm64
```

- `installer/ScreenLink.iss` —— 安装脚本（服务注册/卸载、快捷方式、Program Files、可选的虚拟 HID 组件）
- `installer/build-installer.ps1` —— 先 publish 三件套到 `installer\staging`，再调 ISCC
- 需要 Inno Setup：`winget install --id JRSoftware.InnoSetup -e`（装到 `%LOCALAPPDATA%\Programs\Inno Setup 6`）
- **Inno 官方没有中文语言包**，用社区的简体中译：
  `https://raw.githubusercontent.com/kira-96/Inno-Setup-Chinese-Simplified-Translation/main/ChineseSimplified.isl`
  存到 `%LOCALAPPDATA%\Programs\Inno Setup 6\Languages\ChineseSimplified.isl`
- **安装/卸载的两个坑**（实测）：
  - 安装前要**停服务 + 结束 Agent/界面进程**（exe 被锁 → 退出码 5）；
    但**不要**用 `AppMutex`（静默安装时会弹确认框并默认取消 → 退出码 1）
  - 卸载时要先 `sc config start= disabled`，否则"失败自动重启"会把服务拉起来，
    服务删不掉、文件也因占用而残留
- `installer\ScreenLink.iss` 里段级注释用 `;`（`{ }` 只在 [Code] 段里合法）

## 二之二之二、MSI 安装器（WiX v6）

```powershell
# 产出 artifacts\ScreenLink-1.0.0-win-x64.msi（英文）+ ...-zh-CN.msi（中文）
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1 -SkipPublish   # 复用已发布产物
```

- `installer\ScreenLink.Installer.wxs` —— 安装包本体（UI / 服务 / 快捷方式 / 升级逻辑）
- `installer\Strings.zh-CN.wxl` / `Strings.en-US.wxl` —— **安装向导的全部文案**（单一来源）
- `installer\build-msi.ps1` —— 构建脚本（publish → 剔运行数据 → WiX 编译 → msiexec /a 验证 → sha256）
- `tools\deploy-msi.ps1` —— 把 artifacts 里的 MSI 装到本机（自动提权 → 停服务 → 装 → 清 AgentPath → 起服务）
- `installer\ReleasePayloadRules.ps1` —— 与绿色版共用的负载规则（哪些文件**不能**进包）
- `installer\tools\apply_strings.py` —— 把 .wxl 的文案替换进 .wxs
- `installer\tools\generate-artwork.py` / `generate-licenses.py` —— 品牌位图 / 双语许可协议 RTF

### 为什么不用 WiX 的 `[!StringId]` 机制

WiX v6 上 `[!StringId]` 解析出来是**空串** —— 控件文字、窗口标题全空，安装向导连标题都没有。
所以改成构建前用 `apply_strings.py` 把文案**替换进** .wxs（`.wxl` 仍是唯一来源）。
⚠️ 少一个 key 时脚本会直接失败 —— 不会出现"某台机器上向导没标题"这种玄学问题。

### 安装范围：当前用户 / 整台计算机

`Scope="perUserOrMachine"`（Windows Installer 5.0 双向包）：

| 选择 | 目录 | 服务 | UAC |
|---|---|---|---|
| 仅为当前用户 | `%LOCALAPPDATA%\Programs\ScreenLink\` | **不注册**（普通用户注册不了 SYSTEM 服务） | 不弹 |
| 为整台计算机 | `C:\Program Files\ScreenLink\` | **注册**（LocalSystem，自动启动） | 弹 |

- 两边的**程序文件完全一样**（含 `ScreenLink.Service.exe`）：
  per-user 也装上服务程序本体 —— 用户随时能在界面里「安装服务」
  （`ServiceInstaller.RemoveService` / `DoInstall` 用 `sc create` 指向同目录那个 exe）。
- ⚠️ 服务组件和它的二进制**必须在同一个组件里**（MSI 才知道 ImagePath 指向哪个文件），
  而通用 harvest（`<Files Include="$(PayloadDir)\**" />`）**不支持 Exclude**（WiX v6）——
  所以服务程序被**移出**负载目录，源路径用 `$(ServiceExePath)` 单独传给 WiX。
  两个条件互斥的组件声明同一个源文件是安全的：MSI 会跳过第二次
  （"Won't Overwrite; hash matches source file"，实测安装/卸载都正常）。

### 已安装 → 升级 / 维护；未安装 → 选范围

- 注册表标记 `HKCU|HKLM\Software\ScreenLink`（`InstallFolder` + `Version`）
  → `AppSearch` 找到就进**维护对话框**（修复 / 卸载），找不到才进欢迎页。
- 同版本重装 = 维护（修复）；跨版本 = `MajorUpgrade` 升级。

### ⚠️⚠️ Error 1920：服务"已标记为删除"时建不了同名服务（2026-12-25 实测炸过一次）

**现象**：装新版 MSI → `msiexec` 返回 **1603**，日志里是

```
Error 1920. 错误 1920: 无法安装服务 ScreenLink。
确保所有必要文件都已安装并正确配置，且未被标记为删除。
```

**更惨的是回滚**：MSI 的 `MajorUpgrade` 会**先卸掉旧版本**，
新版本又因为 1920 装不上 → 回滚只能把"半装"状态清干净 →
**结果 Program Files 空了、服务没了、卸载注册项也没了**（等于没装过）。

**⚠️ 判据本身是错的：`sc query` 对"已标记为删除"的服务撒谎。**

SCM 里被 `sc delete` 标记删除的服务（但进程还活着）：

| 查法 | 结果 | 真不真 |
|---|---|---|
| `sc query ScreenLink` | **1060**（"指定的服务不存在"） | ❌ **假的** —— 名字还占着 |
| `Get-Service ScreenLink` | 查不到 | ❌ 假的 |
| `HKLM\SYSTEM\CurrentControlSet\Services\ScreenLink` | **还在** | ✅ **这才是可靠判据** |

⇒ 所以"等 `sc query` 失败"**不够** —— 必须看注册表键。
（注册表键要等**进程退出 + 最后一个句柄关闭**，SCM 才会删掉它。）

**根因链**（MSI 日志里能看得很清楚）：

```
16:58:15  RemoveLegacyService（自定义动作，删旧服务）
16:58:16  ServiceControl(ScreenLink, Action=1 = Stop, Wait=1)
16:59:35  ← 79 秒后失败（1920）
```

`sc delete` 只是"**标记删除**"：服务进程还活着的时候，SCM 里那条记录
一直占着**服务名**。而 MSI 的 `ServiceInstall` 要建**同名**服务 →
名字被占 → 1920。

⚠️ 我们的服务进程**停得很慢**（有些常驻线程退不干净，SCM 要等很久才强杀），
所以这个窗口特别大。

**修法（三处都要有，缺一处就还会炸）**：

1. `ServiceInstaller.IsInstalled()`：**先看注册表键**，再看 `sc query`。
   （只看 `sc query` → "已标记删除"的服务会被当成"没装" → 名字还占着 → 1920。）
2. `ServiceInstaller.RemoveService`（MSI 自定义动作 `RemoveLegacyService` 调的）：
   * `sc delete` 报 **1072 / "已标记为删除"** 或 **1060** 时**不算失败**
     （那是"正在删，等进程退出"）；
   * 然后**等注册表键消失**；
   * 还在 → **强杀 `ScreenLink.Service.exe`** → 再等
     （SCM 里"标记删除"的服务要等**进程退出**才消失，SCM 超时后也是这么干的）。
3. `tools\deploy-msi.ps1`：装之前**等注册表键消失**
   （不只是等 `Status = Stopped`）；15 秒还没消失就**直接杀进程**
   —— 我们马上要卸载它，没必要等它慢慢退。
4. 卸载旧包（1638 分支）之后**同样要等**。

> ⚠️ 为什么 `RemoveLegacyService` 这个自定义动作的位置很关键：
> 它必须排在 `InstallServices` **之前**（MSI 会在 `MajorUpgrade` 卸旧包
> 之后才建新服务）—— 正好就是"旧服务名还占着"的那个窗口。

### ⚠️ 装之前必须顶掉旧版留下的同名服务

MSI 的 `ServiceInstall` 遇到**同名服务**会直接失败（1073）。旧版（Inno Setup / 手工
`sc create`）装出来的服务 MSI 接管不了 → 所以有一个自定义动作：

```xml
<CustomAction Id="RemoveLegacyService" ExeCommand='"[INSTALLFOLDER]ScreenLink.exe" --service-control remove'
              Execute="deferred" Impersonate="no" Return="ignore" />
```

- 排在 `InstallFiles` 之后（那时 exe 已经落到 INSTALLFOLDER 了）、`InstallServices` 之前。
- 用**程序自己**的 remove 动作（`ServiceInstaller.RemoveService`）而不是 cmd.exe：
  先清失败恢复动作 → 停 → 等停稳 → `sc delete` → 等真正消失。
- `Return="ignore"`：老服务删不掉时不要让整个安装失败。

### 服务端点权限（DACL）

服务启动时给**当前登录用户**单独加一条 SDDL ACE（`CCLCSWRPWPDTLOCRRC` = 启停/改配置），
托盘里的「启动/停止服务」就**不用 UAC**了。
⚠️ 账号名必须用 **SID**（中文账号名经命令行传给 sc.exe 会按 ANSI 码页转换 → 报 1337）。
实测：普通用户 `sc stop ScreenLink` → 2 秒停掉 ✓。

### adb 必须进包（三个文件 + 许可声明，缺一不可）

USB 模式需要 `tools\platform-tools\` 下的 **四个**文件（仓库里已放好，共 9.5 MB）：

| 文件 | 作用 | 缺了会怎样 |
|---|---|---|
| `adb.exe` | 主程序 | 代理根本起不来（没有 USB 隧道） |
| `AdbWinApi.dll` | adb 的 USB 层 | 认不到任何 USB 设备 |
| `AdbWinUsbApi.dll` | USB 通信层 | adb 起得来但**连不上任何设备**（最阴的一个） |
| `NOTICE.txt` | Android SDK 再分发许可声明 | 带上 adb 就必须一起带（合规） |

⚠️ 这四项已经进了 `ReleasePayloadRules.ps1` 的**必需文件**检查
（`requiredRelativeFiles`，精确路径校验）—— 少一个，构建直接在"检查必需文件"这步失败，
不会产出半个残缺的包。

⚠️ 没有 adb 时代理**以前**直接 `return 2` → 服务 5 秒重启一次 → 无限闪退循环
（现象是"装完就坏"）。现在改成**自动落到 WiFi**（「auto」的语义本来就是 USB 优先、没有就 WiFi）。

### ⚠️ 卸载必须干净（2026-12-25 实测踩了三个坑）

生命周期测试（卸载 → 装 → 修复 → 升级 → 卸载 → 装回）跑下来，`msiexec /x` 退出码是 0，
但**东西没删干净**。三个坑都在组件的"条件 + 路径"上：

| 坑 | 现象 | 修法 |
|---|---|---|
| **同一路径被两个组件声明** | 快捷方式按"用户版/机器版"拆成两个组件 → 两者指向**同一个 .lnk**（StandardDirectory 跟着安装上下文解析，同一个包里结果一样）→ 卸载时 MSI 认为路径被占，两个组件 `Action: Null` → .lnk 删不掉 | **每个快捷方式只留一个组件**，让 StandardDirectory 自己按上下文解析 |
| **条件组件卸载时不删** | 桌面快捷方式用 `Condition="DESKTOPSHORTCUT=1"` 控制 → 卸载时这个属性不在了 → 条件为假 → 组件不被移除 → .lnk 留在桌面上 | 条件照旧，但**加 `RemoveFile` 兜底**（不看组件条件，卸载时直接删文件） |
| **组件级 RemoveRegistryValue 不生效** | `HKLM\Software\ScreenLink` 的 InstallFolder/Version 卸载后还在 → 下次安装被 AppSearch 判成"装过" → 走维护流程 | 加一个**延迟自定义动作**用 `reg.exe delete "HKLM\Software\ScreenLink" /f` 兜底（卸载本来就提权） |

> 顺带：`SetAddLocal` 动作只接受**单个** Feature 名，传 `A;B` 会报 2711 "Feature name not found" ——
> 想用 Feature 做"可选功能"得另想办法。（后来改用 `RemoveFile` 兜底，更简单。）

### 探针/测试用的 MSI 必须换 UpgradeCode

改服务名/注册表键/ProductCode 做出来的"探针包"，**只要 UpgradeCode 没换**，`MajorUpgrade` 就会
把正式安装当成旧版本卸掉（实测：正式服务被顶掉，卸载注册项变半残）。
`D:\Temp\opencode\msi-test\build-test-msi.ps1` 已经换了。

另一个坑：**截图脚本不要在结尾强杀 msiexec** —— 会在 Windows Installer 里留下卡住的互斥体，
之后所有安装都报 1618「另一安装正在进行」；`msiserver` 停不掉，只能提权 `taskkill` 那个服务进程。

### 安装选项页的三个复选框

| 复选框 | 属性 | 默认 | 动作 |
|---|---|---|---|
| 创建桌面快捷方式 | `DESKTOPSHORTCUT` | 勾 | 快捷方式组件 |
| 安装虚拟显示器驱动 | `INSTALLVDD` | 勾（和 Inno 一致） | `[INSTALLFOLDER]ScreenLink.exe` 的 VDD worker |
| 安装虚拟 HID 驱动 | `INSTALLHID` | 不勾 | 同上，HID worker |

- 两个驱动项只在「为整台计算机安装」时可点（`EnableCondition="INSTALLSCOPE = 1"`）——装驱动要管理员。
- 动作是 **deferred + Impersonate="no" + Return="ignore"**：跑在提权后的服务端会话里；
  驱动装不上（HVCI 拒签等）**不**让整个安装失败，用户还能在界面里再点一次。
- 复用的是程序自己的 worker（`--install-vdd-worker` / `--install-hid-worker`），
  和界面里「安装驱动」按钮走**同一条代码**，不另写一套。

### 代码签名是可选开关

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1 -Sign -PfxPath cert.pfx -PfxPassword ***
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1 -Sign -CertThumbprint <SHA1>   # 证书已装在"个人"存储里
```

没传 `-Sign` 就只打印一行"（未签名）"，**不会让人误以为已经签了**。
signtool 从 PATH 或 `%ProgramFiles(x86)%\Windows Kits\10\bin\*\x64\` 里找。

### adb 从哪来（三种，任选）

1. 仓库 `tools\platform-tools\`（被 `.gitignore` 忽略 —— **clone 下来是没有的**，要自己放）；
2. 环境变量 `SCREENLINK_PLATFORM_TOOLS` 指向现成的 platform-tools 目录；
3. `build-msi.ps1 -PlatformToolsDir <目录>`。
`build-up.ps1` / `build-installer.ps1` 也认这个环境变量。找不到时构建脚本会把这三条路打印出来，
然后在"检查必需文件"这步**失败**（不会产出没有 adb 的包）。

### ⚠️ 做探针 MSI 时必须换 UpgradeCode（2026-12-25 踩到）

想在不碰正式安装的前提下截几张安装向导的图，用改了服务名 / 注册表键 / ProductCode 的"探针包"——
结果 `MajorUpgrade` 按 **UpgradeCode** 认亲：探针包一启动就把正式安装的 ScreenLink 当成旧版本卸掉
（服务没了、卸载项变成半残），自己装了上去。

**规则**：探针 / 测试用的 MSI，`UpgradeCode` **必须**换成另一个 GUID（服务名、注册表键、ProductCode 同理）。
`D:\Temp\opencode\msi-test\build-test-msi.ps1` 已经这么改了。

另一条：**截图脚本不要在结尾强杀 msiexec** —— 会在 Windows Installer 里留下卡住的互斥体，
之后所有安装都报 1618「另一安装正在进行」。`msiserver` 停不掉，只能提权 `taskkill` 那个服务进程。

### 其它打包约定

- **版本号单一来源**：`ScreenLink.Windows.csproj` 的 `<Version>`。MSI 直接读；Inno 由
  `build-installer.ps1` 读出来用 `/DAppVersion=` 传给 ISCC（`.iss` 里是 `#ifndef AppVersion` 兜底）。
- **RuntimeIdentifier** 放在 `windows\Directory.Build.props`（五个 csproj 共用），命令行 `-r` 可覆盖。
- DPI 感知放在 csproj 的 `<ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>`，
  **不要**写回 app.manifest（会报 WFAC010；效果一样）。
- Inno 安装器也改成**共享目录发布**了（以前是单文件，12.7 MB → 现在 ~7 MB，和 MSI / 绿色版一致）。

### DXGI 的原生崩溃（2026-12-24 深夜修）

在 IddCx（虚拟显示器）适配器上建桌面复制会**原生崩溃**（Vortice 的 AV，.NET Core 抓不住 →
代理进程直接死，退出码 0xC0000005）。
⚠️ **不只虚拟屏自己会崩 —— 同一块适配器上的物理输出一样崩**
（实测把采集目标改成虚拟屏，照样崩，崩的还是 `DISPLAY1`）。

→ `DxgiCapture.TryCreate` 改成**两遍**：
第一遍枚举所有适配器，找出**挂着虚拟显示器输出**的那些，**整块跳过 DXGI**（退回 GDI BitBlt）；
第二遍才建复制。
⚠️ 判"是不是虚拟屏"时，**名字对不上就按虚拟屏处理**（fail-safe）——
设备节点刚重启过名字会变（AGENTS.md 第十节），宁可慢也不要崩。


## 二之三、成品目录 `UP\`（绿色版，非安装包）

```powershell
powershell -ExecutionPolicy Bypass -File tools\build-up.ps1
# 产物：
#   UP\Windows\   三件套 + adb + 图标   （65 文件 / 16.3 MB，其中 adb 占 9.5 MB）
#   UP\android\   ScreenLink.apk        （0.83 MB）
```

和 `二之二` 的区别：`installer\` 产出 **Setup.exe**（装到 Program Files、注册服务）；
`tools\build-up.ps1` 产出 **解压即用的绿色版**（自己用 / 给同事试用）。

### 为什么是「共享目录」而不是「三个单文件 exe」

实测（2026-12-06，同一台机器）：

| 方案 | 体积 | 文件数 | 界面启动 | 内存 |
|---|---|---|---|---|
| 3×单文件（TFM 带 SDK 版本） | 85.8 MB | 4 | — | — |
| 3×单文件（TFM 去掉版本） | 12.7 MB | 4 | 0.88 s | 121 MB |
| **共享目录（TFM 去掉版本）** | **6.5 MB** | 55 | 0.94 s | 121 MB |
| 自包含共享目录 | 147.7 MB | 287 | — | — |

- **省一半体积**：三个 exe 共用同一份 `ScreenLink.Windows.Core.dll` + Vortice/SharpGen；
  单文件模式会各拷一份
- **启动速度一样**（0.88 vs 0.94 s，噪声范围内）。单文件首次运行要往 `%TEMP%\.net\` 解包
- **不能合成一个 exe**：服务在 Session 0，必须用 `CreateProcessAsUser` 在**用户会话**里
  另起 Agent 和界面 —— 那是两个独立进程且必须跨会话。三个 exe 是架构决定的

### ⚠️ TFM 里的 Windows SDK 版本号 = 24 MB

`<TargetFramework>net8.0-windows10.0.19041.0</TargetFramework>` 会让 MSBuild 自动拉
CsWinRT 投影包，产出 **`Microsoft.Windows.SDK.NET.dll`（24 MB）**。
但本项目**一个 WinRT API 都没用**（采集走 P/Invoke + Vortice，编码走 Media Foundation）。
改成 `net8.0-windows` 后单程序从 27 MB 降到 3 MB。

> DPI 感知由 `app.manifest` 显式声明（`PerMonitorV2`），**不受 TFM 影响**，已实测界面无变化。
> 以后真要再用 WinRT API（比如 `GraphicsCapturePicker`），就得把版本号加回来。

### 单文件 exe 的解包代价

`PublishSingleFile=true` 的 exe 每次启动都往 `%TEMP%\.net\<hash>\` 解包（本站实测
现网部署产生了 7.8 MB 的临时副本）。改共享目录后这笔开销和磁盘占用都没了。

### `Microsoft.Extensions.*` 是从哪来的

`ScreenLink.Service` 用了 `Microsoft.Extensions.Hosting`（8.0.x）。它**不占多少**（几百 KB），
但会带 `System.Diagnostics.EventLog*.dll`（约 950 KB）。真要进一步压体积，
可以把服务改成手写 `ServiceBase`——**不建议**，为 1 MB 牺牲可维护性不值。


## 三、⚠️ 血泪规则（违反过就要付出代价）

### 1. 绝不用 PowerShell 的 Get-Content / Set-Content 读写源码

`Get-Content -Raw` 按 **ANSI(cp936)** 解码 UTF-8，`Set-Content -Encoding UTF8` 再写回 →
**中文全变乱码、还会吃掉换行和引号**。
2026-12-04 就是这么把 `ScreenLinkService.kt`（1800 行）弄坏的，事后靠 .NET 的 cp936 编码器
手工逆映射 + 421 个洞的词频/标点打分才还原回来。

**正确做法**：

```powershell
$t = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText($p, $t, (New-Object System.Text.UTF8Encoding($false)))
```

或者直接用 edit / write 工具。

### 2. `.ps1` 必须带 UTF-8 BOM

PowerShell 5.1 读**无 BOM** 的 .ps1 会按 ANSI 解码 → 中文注释变乱码 → **语法错误**
（`Unexpected token`）。写完 .ps1 立刻补 BOM：

```powershell
[System.IO.File]::WriteAllText($p, $t, (New-Object System.Text.UTF8Encoding($true)))
```

### 3. 写完代码后必须自查编码

```powershell
# 有没有乱码（乱码串按 gb18030 编码回来必然是合法 UTF-8）
python -c "..."   # 见 docs/GENERALIZATION-PLAN.md 里的扫描脚本思路
```

### 4. 改完 .xaml 必须编译 + 启动验证

WPF 的 XAML 是**运行时解析**的，编译能过但**启动就崩**（`XamlParseException`）。
崩溃点通常是：

- `Command="SomeCommandName"` —— 字符串会喂给 `CommandConverter`，它只认内置命令名，
  认不出就抛 `NotSupportedException`。改用 `RoutedUICommand` 资源 + `{StaticResource}`。
- `Modifiers="None"` —— `ModifierKeysConverter` 不认 "None"。不写 Modifiers 属性本身就是 None。

**验证 WPF 界面改动的标准流程**（比"编译过"强得多，能抓到运行时解析错误）：

```powershell
# 1) 编译（抓 XAML 语义错误，比如属性名不存在）
dotnet build ScreenLink.Windows\ScreenLink.Windows.csproj -c Release

# 2) 发布 + 部署（先停服务，否则服务会把老 exe 重新拉起来，测的其实是老版本）
dotnet publish ... -p:PublishSingleFile=true -o windows\publish
Stop-Service ScreenLink -Force
Get-Process ScreenLink, ScreenLink.Agent -ErrorAction SilentlyContinue | Stop-Process -Force
Copy-Item windows\publish\ScreenLink.exe "C:\Program Files\ScreenLink\" -Force

# 3) 启动（不要带 --tray，否则窗口不显示，只有托盘图标）
Start-Process "C:\Program Files\ScreenLink\ScreenLink.exe"

# 4) 截图：RDP 会话里 CopyFromScreen 会失败 → 用 PrintWindow(hwnd, dc, 2)
#    （MfTest 里 CapAb.cs / CapCmp.cs 有现成实现）
```

**用 UI Automation 点按钮 + 截图**，比肉眼点靠谱（能重复、能断言）：

```powershell
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[System.Windows.Automation.AutomationElement]::RootElement
$cond=New-Object System.Windows.Automation.PropertyCondition(
  [System.Windows.Automation.AutomationElement]::ProcessIdProperty, (Get-Process ScreenLink).Id)
$w=$root.FindAll([System.Windows.Automation.TreeScope]::Children,$cond)[0]
$btnCond=New-Object System.Windows.Automation.PropertyCondition(
  [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
  [System.Windows.Automation.ControlType]::Button)
foreach($b in $w.FindAll([System.Windows.Automation.TreeScope]::Descendants,$btnCond)){
  if($b.Current.Name -eq '设置'){ $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
}
```

### 4.1 WPF 的几个 API 陷阱（2026-12-05 踩到）

- **`GradientStop` 没有 `StopOpacity` 属性** —— XAML 编译期报 MC3072。
  半透明要写进颜色的十六进制里：`Color="#99000000"`（前两位 = alpha）。
- **`Transform3DGroup` 不能赋给 `RenderTransform`** —— 两套继承链：
  `Transform`（2D）≠ `Transform3D`（3D）。`UIElement.RenderTransform` 只吃 2D 的 `Transform`。
  真 3D 得用 `Viewport3D` + `ContentVisual3D`，但那样**命中测试全废**
  （`ContentVisual3D` 不参与 hit test）→ 里面的下拉框/复选框点不动。
  所以"翻页"这种效果用 2D 的 `ScaleTransform` + `RotateTransform` 模拟就够了。
- **`RotateTransform3D` 没有 `AxisAngleY`** —— 它的旋转角在 `Rotation` 属性里
  （`AxisAngleRotation3D`），但因为上面那条用不上。
- **`Button` 在这个项目里是二义的** —— `UseWindowsForms=true` 把
  `System.Windows.Forms.Button` 也加进了隐式 using。写 `System.Windows.Controls.Button`。
- **`Storyboard.SetTargetProperty` 要 `PropertyPath`，不是 `DependencyProperty`** ——
  `new System.Windows.PropertyPath(UIElement.OpacityProperty)`。

### 4.5 设置锁 + 配置加密（2026-12-25 新增）

**要解决的问题**：任何本机登录用户双击 `ScreenLink.exe` 都能打开界面改配置；
配置目录对**所有登录用户**是 Modify（原来 ACL 里那条 Modify 是给每个人的），
绕过界面直接改配置文件也行。而 `screenlink.json` 里**明文**躺着配对码、deviceId、
共享目录、auto-logon 相关项 —— 拿到这个文件就能连上这台电脑。

**做了两层**：

#### 一、配置目录权限（根治）

| 谁 | 权限 |
|---|---|
| SYSTEM / Administrators | 完全控制 |
| **拥有者**（第一个登录的用户） | 读 + 写 |
| 其他登录用户 | **只读** |

拥有者 SID 记在 `HKLM\Software\ScreenLink\OwnerSid`：
普通用户要能**读到**（界面判断自己是不是拥有者），但只有服务（SYSTEM）能**写** ——
否则任何人都能把自己改成拥有者。服务启动时若还没有，就定给第一个登录的用户。

#### 二、设置锁 + 配置加密

- **双击打开界面先要密码**（`App.OnStartup` 里在建窗口之前拦掉，密码不对 → 界面都不给看）。
- 改了设置也要密码才能落盘（`SaveOptionsToDisk` → `EnsureUnlockedForWrite`）。
- **配置文件用密码派生的密钥加密**：`AES-256-GCM`（带认证标签 —— 篡改配对码会被直接发现），
  文件格式：`"SCFG1\0"` + salt(16) + nonce(12) + tag(16) + 密文。
- **密码怎么存**：`PBKDF2-HMAC-SHA256` 21 万次 → KEK；
  锁文件（`ui-lock.dat`）再用 `DPAPI(CurrentUser)` 加密 —— 别的账户读到也解不开。
- **服务/代理怎么读加密配置**（它们是 SYSTEM，拿不到用户密码）：
  界面设锁/改密码时，把同一把密钥用**机器密钥**（`DPAPI LocalMachine`）包一份，
  放在 `svc\key.dat`（**只有 SYSTEM 能读**的目录）；
  交接文件放用户自己的 AppData（`%LOCALAPPDATA%\ScreenLink\key-share.dat`），
  服务每 5 秒捡一次 → 存进 `svc\` → **交接文件删掉**（明文密钥不在盘上久留）。
- 入口：托盘「设置锁…」，或命令行 `ScreenLink.exe --ui-lock`（排障用，不走单实例）。

**没上锁时行为完全不变**（明文配置、路径照旧）—— 不影响现有用户。

**怎么用**：

1. 托盘右键 →「设置锁…」→ 设个密码（≥4 位）。此刻配置就被加密落盘了。
2. 以后双击 `ScreenLink.exe` 会先要密码；密码不对 → 界面都不给看。
3. 忘了密码：配置目录里的 `ui-lock.dat` 删掉即可（会退回明文配置，界面恢复正常）。
   服务侧的密钥副本在 `svc\key.dat`（只有 SYSTEM 能读）。

**怎么验**：

```powershell
cd windows\MfTest\bin\Release\net8.0-windows\win-x64
.\MfTest.exe locktest          # 配置加密的自测（29 个用例）
# 盘上是不是加密的：
Get-Content "$env:ProgramData\ScreenLink\screenlink.json" -TotalCount 1
# 应该是乱码二进制，而不是 "{"
```

### 4.6 设置锁 / 配置加密：五个会「把用户设置弄丢」的坑（2026-12-25）

上面写的是**设计**。真正做起来之后又挖出五个坑，每一个都会**静默毁掉用户的设置**，
而且现场几乎无法复现 —— 现在都有对应的自测守着。

| # | 坑 | 症状 | 修法 |
|---|---|---|---|
| 1 | **服务找不到交接文件** | 服务是 **SYSTEM** 进程，`GetFolderPath(LocalApplicationData)` 指向 `systemprofile` —— **不是登录用户的 AppData**。界面把密钥交接文件写在用户的 `%LOCALAPPDATA%\ScreenLink\` 里，服务**永远捡不到** | 服务按**拥有者的用户目录**找：`HKLM\Software\ScreenLink\OwnerSid` → 注册表 `ProfileList`（键名就是 SID）→ `<profile>\AppData\Local\ScreenLink\key-share.dat`（`ServiceKeyStore.HandOffSearchPaths`） |
| 2 | **没有密钥的进程用明文覆盖加密配置** | 服务/代理刚起来还没拿到密钥时，`TrySave` 写的是**明文** —— 用户的加密配置被默认值覆盖（加密没了、设置也没了） | `TrySave` 里：`磁盘上已加密 && 本进程没密钥` → **直接不写**，并记 `LastSaveWarning` |
| 3 | **解密失败被当成「配置损坏」** | 密钥不对 / 文件被改过 → 走「损坏恢复」分支 → **备份 + 用默认值覆盖** → 配对码和 deviceId 全丢，所有平板都得重新配对 | 加密文件解密失败**单独处理**：只记警告，**磁盘上的文件一个字节都不动** |
| 4 | **原子替换被并发读挡住** | `File.Move(tmp, path, overwrite:true)` 需要目标文件有 **DELETE** 权限；别的进程正拿着这个文件（服务/代理每秒都在读）时就会抛 IOException。症状：「启用密码」**偶尔**失败（锁文件写了、配置没加密） | 读的时候用 `FileShare.ReadWrite \| FileShare.Delete`（`ConfigCrypto.OpenShared`），改名再加**重试**（`AtomicFile.Replace`） |
| 5 | **移除锁不要密码** | 配置是用「密码派生的密钥」加密的 —— 没有密码就解不开。硬删锁文件 = 配置**永久锁死**（服务/代理也读不了） | `UiLock.Clear(password)` 必须验密码；界面上弹密码框 |

> **另一个坑（差点踩）**：交接文件里是**机器密钥（DPAPI LocalMachine）包装过的配置密钥**，
> 而 `CRYPTPROTECT_LOCAL_MACHINE` 的语义是「**本机任何账户**都能解开」（保护的是机器，不是用户）。
> ⇒ 交接文件**绝不能**放在配置目录（那儿其他登录用户只读也能读到）→ 必须放**用户自己的 AppData**。
> `svc\key.dat` 同理，所以那个目录的 ACL 收到**只有 SYSTEM**。

#### 调用方必须认「这次没读到配置」

`OptionsStore.Load()` 在「配置已加密但本进程没密钥」/「I/O 出错」这两种情况下
返回的是一份**空默认值**（不是真实配置）。
⇒ 新增 `OptionsStore.LastLoadSucceeded`：false 就表示「这份是假的」。
**调用方绝不能拿它跟上一份配置比差异** —— 那会把默认值当成用户的修改应用下去
（实测症状：代理把采集源从 `screen` 改回默认的 `session0`）。
服务（`ReloadOptions`）和代理（`ApplyConfigChanges`）都要先判这个标志。

#### 锁窗口的两条交互

- 「设置 / 修改密码」失败时要把**真实原因**显示出来（`UiLock.LastError`）：
  只报一句"设置失败"，用户完全没法判断该做什么。
- 「移除密码」要**先输密码**（`PasswordPromptWindow.Ask`）。

#### 改密码必须先输**当前**密码（否则配置直接报废）

配置文件是用**旧密钥**加密的。改密码时如果不解密就拿新密钥"重新加密"，
结果是旧密钥解不开、新密钥也解不开 —— **配置永久报废**，而且没有任何补救手段。

⇒ `UiLock.Set` 现在：
* 已经设过锁而进程**没解锁** → 直接拒绝（`LastError` 说明原因）；
* 配置本来就是加密的 → 先用**当前会话密钥**解回明文，再换新密钥加密；
* 界面上「设置 / 修改密码」会先弹一次密码框要**当前密码**。

#### 托盘实例不在开机时弹密码框

代理会用 `--tray` 拉起界面（开机自启）。锁启用时如果在这里就弹密码框，
**每次登录都得输一次密码**。

⇒ 现在：
* `--tray` 实例**不**在 `App.OnStartup` 里拦（开机不打扰）；
* 改成「**要显示界面时**才问密码」—— `MainWindow.ShowFromTray` 里拦；
* 双击图标走的就是 `ShowFromTray`（单实例：第二个进程通知第一个显示窗口），
  所以**双击照样要密码** ✓。

#### ⚠️⚠️ 加密的配置**不能**挂成 `Microsoft.Extensions.Hosting` 的宿主配置

```csharp
// ❌❌❌ 千万别这么写（我们踩过）
builder.Configuration.AddJsonFile(
    Path.Combine(OptionsStore.ConfigDirectory, ServiceOptions.FileName),
    optional: true, reloadOnChange: true);
```

设置锁启用后 `screenlink.json` 是**加密**的（文件头 `"SCFG1\0"`），
而 `Microsoft.Extensions.Configuration` 的 JSON provider **只会当普通 JSON 解析**
→ 宿主构建时抛

```
System.IO.InvalidDataException: Failed to load configuration from file
'C:\ProgramData\ScreenLink\screenlink.json'.
 ---> JsonReaderException: 'S' is an invalid start of a value.   ← 那个 S 就是 SCFG1 的 S
```

→ **服务进程起不来**。

**症状极具迷惑性**（这是最坑的地方）：

| 场景 | 看到的现象 | 真正的根因 |
|---|---|---|
| MSI 安装 | `ServiceInstall` **成功**，但 **StartServices 等 60 秒超时** → **Error 1920**（"无法安装服务"）→ 整个安装回滚 → **装完等于没装** | 服务进程启动就崩了 |
| 平时运行 | 服务崩溃循环 | 同上 |

⇒ 看到 1920 **先去看服务有没有崩**（事件日志 → 应用程序 → ".NET Runtime" 事件 1026，
那里有完整堆栈），别盯着"服务名冲突"查 —— 我为这个查了好几轮。

**修法**：不挂。配置的读取**统一走 `OptionsStore`**（它认识加密格式、也管
"本进程没有密钥"这种情况）。服务里没有任何人读 `IConfiguration`，不挂就是对的。

⚠️ 同类问题还有两处（已一起修）：直接 `JsonDocument.Parse(File.ReadAllText(config))`
读配置的地方 —— `LogPaths.Directory`（找日志目录）和界面里的分辨率下拉框。
现在统一走 `OptionsStore.TryReadConfigJson(out string json)`：
**只读**、认加密格式、没密钥就返回 false（调用方退回默认值）。
⚠️ 不能用 `OptionsStore.Load()` 干这事 —— 它**有副作用**（缺配对凭据时会写回配置）。

### 4.8 ⚠️⚠️ 解码端**不认码流里的 matrix** —— 所以要送 BT.601 而不是 BT.709（2026-12-25 实测推翻旧结论）

> 上一节（4.7 那条"去雾"的结论）说"把 SPS 的 VUI 改成 full_range + BT.709 就对了"。
> **那半句是错的** —— 只有 range 生效了，**matrix 根本没生效**。

#### 实测证据（纯色对照，一步步排除）

| 实验 | 结果 | 说明 |
|---|---|---|
| ① 主机上抓虚拟屏的**源**像素 | 纯红 = **(255,0,0)** | 我们的采集链路没偏 ✓ |
| ② 用生产编码器编出码流，**ffmpeg 强制按 BT.709 全范围解** | **(254,0,0)** ✓ | **数据本身完全正确**，VUI 声明也正确（`full_range=1 / matrix=1`）✓ |
| ③ 同一个码流，**ffmpeg 默认解** | **(232,0,2)** | 默认按 **BT.601** 解 ⇒ BT.601 解 BT.709 数据就是这个偏色 |
| ④ 平板上实测（整屏纯色 + `adb screencap`） | 红 (255,0,0)→**(233,51,35)**、绿→**(117,251,76)**、蓝→**(0,0,243)** | **红变橙、绿变黄** = 典型 BT.601 解 BT.709 |
| ⑤ 平板上**灰阶** | 255→254、128→**128**、0→0 | **range 被正确识别**（只是 matrix 没认） |
| ⑥ 墙纸（柔和蓝）区域 源 vs 平板 | 差 (R+7, G-1, B-4) | 蓝本来就接近 BT.601 ⇒ 肉眼看不太出来；**饱和的红/绿才明显** |

⇒ **结论：解码端（安卓平板、ffmpeg 等一大票）默认按 BT.601 解 YUV→RGB，
不按码流 VUI 里的 matrix_coeffs 走**（range 倒是认的）。

#### 修法：数据改成 **BT.601**，范围仍是**全范围 0~255**

`ScreenCapture.BgraToNv12` 的系数（8.8 定点，×256）：

```
Y  = ( 77R + 150G +  29B + 128) >> 8     → 0.3008/0.5859/0.1133   (BT.601)
Cb = (-43R -  85G + 128B      ) >> 8 + 128 → -0.1680/-0.3320/ 0.5
Cr = (128R - 107G -  21B      ) >> 8 + 128 →  0.5   /-0.4180/-0.0820
```

配套改三处，**都要一致**：

| 位置 | 改成 |
|---|---|
| `ScreenCapture.BgraToNv12`（3 个实现：`IntPtr` / `byte[]` / `ScaleAndBgraToNv12`） | 上面的 BT.601 系数 |
| `SpsVuiPatcher` | `matrix_coefficients = 6`（BT.601）、`primaries=1`、`transfer=5`、`full_range=1` |
| `H264Encoder` 的媒体类型 | `MF_MT_YUV_MATRIX = MFVideoTransferMatrix_BT601` |
| 安卓 `H264Decoder` 的 MediaFormat | `KEY_COLOR_STANDARD = COLOR_STANDARD_BT601`（认**容器声明**的解码器比认 VUI 的多） |

> ⚠️ `SpsVuiPatcher` 有两条写入路径（编码器没写 colour_description → **插入**；
> 编码器写了 → **原位覆盖**），**两条都要写 BT.601** ——
> 覆盖那条以前还留着旧的 `matrix=1`，改的时候差点漏掉。

**为什么 BT.601 反而更稳**：BT.601 是**绝大多数解码器的默认假设**。
送 BT.601 ⇒ 认 VUI 的解码器按我们声明的 BT.601 解 ✓、不认的（默认 BT.601）也解对 ✓ —— **两种都准**。
送 BT.709 ⇒ 只有认 VUI 的那一种准 ✗（实测安卓平板就不认）。

> 代价：BT.601 的亮度权重（0.299/0.587/0.114）和 BT.709 不同，
> 但**只要编解码两端一致，RGB 往返是精确的**（实测 ffmpeg 默认解 = 255,0,0 ✓）。

#### ⚠️ 实测补一刀：**平板对矩阵不敏感**，残留的去饱和来自**平板显示管线**

把两种方案都在平板上实测（纯色整屏 + `adb screencap`）：

| 方案（数据 / VUI / 安卓声明） | 纯红实测 | 纯绿实测 | 纯蓝 | 白 / 灰阶 |
|---|---|---|---|---|
| 三处都 BT.709 | (233, 51, 35) | (117, 251, 76) | (0, 0, 243) | 全对 |
| 三处都 BT.601 | (234, 51, 36) | (117, 251, 76) | (0, 0, 244) | 全对 |

**⇒ 两套方案在平板上几乎没差别** ⇒ 平板根本不是"按我们的矩阵解"的，
残留的"红里 +51G / 绿里 +117R"（= 去饱和）是**平板自己的显示管线**加的
（MIUI 的显示色彩处理 / 广色域转换 / `screencap` 本身的色彩空间换算）。

⇒ **Windows 侧已经到头了**：采集 → 编码 → 码流 这条链路
在主机上用 ffmpeg 强制解验证是**精确还原**的（254,0,0 ✓）。
平板上剩下的偏色只能从**平板的显示设置**下手：
"显示 → 色彩增强 / 护眼模式 / 广色域 / 夜览"，关掉护眼（滤蓝）会明显变鲜艳。

> 顺带：`(234,51,36)` 这个值**肉眼仍然是"红"**（手机上几乎看不出偏橙），
> 真正扎眼的是**绿色偏黄**（0,255,0 → 117,251,76）。
> 用户看到的"偏灰"多半是护眼模式 + 缩放/锐度的叠加，不是码流坏了。

**⇒ 为什么最后还是选了 BT.601**（而不是回到 BT.709）：
**认 VUI / 认容器声明的解码器**（比平板守规矩的设备）必须和数据一致才解得对，
而**不认的解码器**（默认按 BT.601）只有在我们送 BT.601 时才解得对 ——
BT.601 是**兼容性最好**的那一套（"两种解码器都准"）。

#### 怎么自己验（不用平板）

```powershell
cd windows\MfTest\bin\Release\net8.0-windows\win-x64
.\MfTest.exe encsolid D:\Temp\encsolid     # 纯色过一遍生产编码器 -> 6 个 .h264
ffmpeg -i red.h264 -f rawvideo -pix_fmt rgb24 -   # 默认解（= 解码端的默认行为）
# 期望：red -> (255,0,0) 之类，误差 <= 2
```

⚠️ 判据要选对：**"默认解"准**才是真的通吃；
"强制 bt709 解"准只说明数据对、声明没用。

#### 自测

```powershell
cd windows\MfTest\bin\Release\net8.0-windows\win-x64
.\MfTest.exe locktest      # 29 个用例
```

覆盖：加密往返 / 认文件头 / 错密钥 / 篡改 / 换密钥 /
真实路径（设锁 → 交接 → 服务捡走 → 服务读配置）/
**没有密钥不许明文覆盖** / **解密失败不动文件** / **移除锁要密码** / SID→用户目录解析。

> ⚠️ 自测里的交接文件路径**必须重定向**（`ServiceKeyStore.HandOffPathOverride`）——
> 否则测试会把**测试密钥**写进真实用户的 AppData，服务捡走之后就乱了
> （这个坑踩过一次：测试跑完，真实环境的交接文件里躺着一把测试密钥）。

> ⚠️ 相关的坑：
> - `System.Security.Cryptography.ProtectedData` 在 .NET Core 里被拆出去了（要额外引 NuGet），
>   这里直接 P/Invoke `CryptProtectData`/`CryptUnprotectData`，零依赖（见 `ServiceKeyStore.cs`）。
> - `MessageBox` 在这个项目里是**二义的**（WPF / WinForms 都叫这个名字，`UseWindowsForms=true`）——
>   一律写全 `System.Windows.MessageBox`。
> - 「已加密但当前进程没有密钥」时**不能**当成"配置损坏"去重置 —— 那会把用户设置全清了
>   （`OptionsStore.Load` 里专门为这种情况返回默认值 + `LoadWarning`，不走损坏恢复分支）。
> - **`HMAC.TransformBlock(..., null, 0)` 会抛 ArgumentNullException**（输出缓冲不能传 null）。
>   `ConfigCrypto.DeriveKey` 一开始就踩了这个：锁文件写出来了、配置却没加密，
>   而且只在"装完 + 点一次设锁"之后才暴露 → 现在有自测守着：
>   **`MfTest.exe locktest`**（往返 / 认文件头 / 错密钥 / 篡改 / 换密钥 …）。

### 5. ANSI 工具读的文件必须是纯 ASCII（2026-12-05 踩到）

`makecat` / `inf2cat` / `signtool` 这类老工具按**系统 ANSI 代码页（936）**读文件。
UTF-8 中文里有些汉字的**次字节是 0x5C（反斜杠）** → 被当成续行符 → **把下一行吞进注释**。

同一个坑在 **MSVC** 上也成立：源文件里有中文注释又不加 `/utf-8` 时，MSVC 按 936 读，
某行中文的尾字节 0x5C 会把行尾"续"到下一行 → 注释错位 → 后面全是语法错误
（表现为莫名其妙的 "p 未声明"）。

- `.c/.h` 编译：**必须加 `/utf-8`**（否则中文注释会吃掉代码）
- `.rgs` / 给 ANSI 工具读的清单文件：**只写 ASCII**（中文注释直接删掉）

### 6. Android：`onCreate` 里 `lateinit` 的初始化顺序（2026-12-05 踩到）

平板 App 更新后**启动即退出**（`kotlin.UninitializedPropertyAccessException: lateinit property prefs
has not been initialized`）。原因：`setupCalibration()` 在 `prefs = getSharedPreferences(...)`
**之前**被调用，而滑块的 `apply()` 里要 `prefs.edit()`。

Kotlin 编译器**不会**报这个错（`lateinit` 就是把检查推迟到运行时），所以：

- 改完 `MainActivity.onCreate` **必须真机启动验证**（`adb install -r` + `am start` + 看 logcat），
  光 `assembleDebug` 通过不代表能起来；
- 凡是 `setupXxx()` 会在初始化时**立刻读/写偏好**的，偏好必须在它之前就绪；
- 附带坑：`setupCalibration()` 的 `apply()` 会把当前偏移**写回** prefs，
  所以 `calibX/calibY` 也必须**先**从 prefs 读回来 —— 否则用户调好的校准每次启动都被清零
  （这种"不崩但丢设置"的 bug 比崩溃更阴）。

### 7. 触摸/键盘链路的 5 个坑（2026-12-05 一次全挖出来）

**① 涟漪画在了错误的坐标系里**
`TouchRippleView` 是 `container` 的子 View，但触摸坐标 `event.getX()` 是
**videoView（SurfaceView）** 的视图坐标 → 圆圈会画在手指左边几百像素处。
画之前必须 `+ videoView.left / + videoView.top` 换算到容器坐标。

**② 功能键一次点击发两遍**
`FunctionKeyBar.addKey()` 里同时挂了 `setOnClickListener`（UP 时触发）
**和** `enableRepeat()`（DOWN 时立刻触发）→ 按一次发两个键
（Windows 上 Tab 跳两个字段）。**普通键只能留触摸监听器**，
修饰键才用 `setOnClickListener`。

**③ 采集端取帧取了"最旧"的一帧 → 白白多 1~2 帧延迟**
`ThreadedCapture.TryTakeFrame` 原来按采集序号取**最旧**的。
采集是流水线（多线程并行，产出比发送快），队列里常驻 1~2 帧旧画面，
取最旧 = 屏幕上显示的是 40~80ms 前的内容，而那些帧**根本没人看**。
→ 现在永远取**最新**的一帧，更旧的直接丢（缓冲还回池子）。

**④ 自适应分辨率无限震荡（每次震荡都重建编码器 + 平板解码器）**
判断依据原来是"单帧耗时"（采集+编码+发送），但采集是流水线 ——
消费端取帧时**有时**要等新帧（35ms），**有时**帧早转好了（0.1ms），
这个值在 0 和 37 之间乱跳 → 缩放系数 `100% → 90% → 97% → 100%` 无限循环，
实测**每 10 秒一次**，画面周期性卡顿。
→ 改用**实测帧率**（`MeasuredFps`，1 秒窗口）跟目标帧率比：
明显达不到（< 目标×0.75）才降一档；升回去要求**连续两次**达标（迟滞）；
降了还不见效就恢复并停止折腾。

**⑤ 滚轮慢速滑动完全滚不动**
协议里 Scroll 的 `y` 以前是"每秒多少屏"（小数），
Windows 侧 `SendScroll((int)ev.Y)` **直接截断** → 0.6 屏/秒变成 0 → 滚不动。
→ 现在 `y` 的单位是**滚轮格数（可小数）**，Windows 侧用 `_scrollCarry` **累积零头**
（攒够一整格才发，一格不丢）；平板端一次甩动按惯性（0.25 秒）换算格数，
并**拆成 5 步、每步隔 40ms** 发出去 → Windows 上是平滑滚动不是瞬移。
（协议语义变更，`docs/PROTOCOL.md` 已同步）

### 怎么验证"点得准不准"（别再靠猜）

坐标链有 4 段，每段都能单独证伪：

| 环节 | 怎么证伪 |
|---|---|
| 平板：手指 → 归一化坐标 | App 日志「触摸链: raw=… view=… vv.left=… rect=… video=… -> norm=(x,y)」 |
| Windows：归一化 → 桌面绝对坐标 | Agent 日志「触摸回传: Down 归一化(…) → 桌面(x,y)，区域 …」 |
| 注入：桌面坐标 → 真实光标 | Agent 日志「注入校验: 请求(x,y) 实际(x,y) 偏差(dx,dy)」 |
| 端到端 | 平板上点视频**最左/最右边缘** → 桌面坐标应分别≈0 和 ≈区域宽 |

**注入校验**（`VerifyCursor`，注入完立刻 `GetCursorPos` 对比）是关键的一环：
偏差≈0 → 注入没问题，偏移在上游；偏差几十像素 → 注入这一环坏了。
实测平板上三个点（最左/中/最右）偏差都是 **1px**（纯取整）→ 链路是准的。

### adb 输入注入：平板行，手机不行（但 monkey 行）

- 平板 `30481af8`：`adb shell input tap/swipe` **完全可用** → 可以自动化测手势
- 手机 `2b246389`（Xiaomi 15 Ultra / HyperOS）：`input tap/keyevent` **全部无效**
  - 报错：`SecurityException: Injecting input events requires ... INJECT_EVENTS permission`
  - **不是权限没授予**！`dumpsys package com.android.shell` 显示
    `android.permission.INJECT_EVENTS: granted=true`
  - 真正的原因：HyperOS 的「USB 调试（**安全设置**）」没开。
    `sendevent` 也一样 `Permission denied`（触摸屏节点 `/dev/input/event7`
    是 `root:input` 660，shell 不在 `input` 组）
  - **绕过办法：`adb shell monkey`** —— monkey 是 instrumentation，自带注入权限，
    能正常派发触摸（logcat 里能看到 `Monkey touch` 设备被创建）
- 手机上没装 `uiautomator` 的 dump 权限（`uiautomator dump` 拿到的
  是**别的 App** 的层级），别拿它当依据

### 在这个 RDP 会话里，合成鼠标输入完全无效（2026-12-10 踩到）

想让脚本点一下 Windows 界面（验证「浏览平板文件」能不能点进去），试过
`SetCursorPos` + `mouse_event`、`SendInput` + `MOUSEEVENTF_ABSOLUTE`、
`SetForegroundWindow` 后再点 —— **全部无效**：`SetCursorPos(1500,900)` 之后
`GetCursorPos` 读回来是 `(0,0)`，光标压根没动。这是 RDP 会话的输入不走
合成输入的路子（和 `CopyFromScreen` 失败是同一类问题）。

**结论：别在这个会话里用合成鼠标去"点"。** 用 UIA 驱动：

```powershell
# 找到元素 → 直接 Invoke（前提：它是 Button 之类有 InvokePattern 的控件）
$b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
```

这带来的一个副作用很有价值：**WPF 里用 `Border` + `MouseLeftButtonUp` 做的
"可点行"没法用 UIA 驱动**（Border 不可聚焦、没有 InvokePattern），
等于键盘 / 读屏软件 / 自动化全都点不到。所以凡是"可点的行"，一律用
`Button` + 自定义 Template（透明背景 + hover 高亮），别用 Border。

### 查 WPF 按钮要按索引，别按名字

`Name` 走的是 PowerShell → UIA 的编码链路，中文常被 ANSI 解码搞坏
（`接收目录` 变成乱码）。**先 dump 出 `idx / y / x / w / namelen` 再按下标点**
（本节上面的脚本就是这么做的）。行加 `AutomationProperties.Name` 之后
`namelen` 才不是 0，也才好认。

### 手机上的设置面板：宽度别乱改（已还原成 760dp）

设置浮层是**固定 `760dp` 宽、两列**，居中显示。

| 设备 | 横屏可用宽 | 760dp 是否放得下 |
|---|---|---|
| 平板 Pad 6S Pro（3048x2032 @400dpi） | 1219dp | 放得下（占 62%） |
| 手机 15 Ultra（2400x1080 @450dpi） | 853dp | 放得下（占 89%） |

**所以两个设备共用一套布局就够了，不需要资源限定符、也不需要运行时判断列数。**

> ⚠️ 踩过的坑（2026-12-05）：曾经把宽度从 760dp 改成 **1100dp**（理由是"平板有 1219dp，
> 用满一点好看"）→ 平板上面板占了 90%、显得过宽；同时一不做二不休又加了一整套
> `layout-sw600dp/` 双布局 + `ui/SettingsLayout.kt` 运行时判定 + 单测 + `onConfigurationChanged` 里
> `recreate()` 的分支。**这套东西全部已删除**，回到 760dp 单布局。
> 教训：**没量过实际效果就别改布局常量**；改宽度前先算 `屏幕宽dp ÷ 760dp` 的占比。

- 桌面图标名字用 `values-sw600dp/strings.xml` 区分（平板叫「ScreenLink 副屏 · 平板」）——
  这条**保留**，它跟布局无关，纯改名，对 Windows 端零影响
- 面板高度是 `wrap_content`（内容本身一屏放得下，不需要滚）
- 若将来 MiniLED/折叠屏把横屏宽度压到 760dp 以下，**那时再加限定符**，别提前抽象

> **为什么不拆成两个 APK**（`ScreenLinkForAndroidMobile` / `ScreenLinkForAndroidPad`）：
> Windows 端到处硬编码了包名 `com.screenlink.android`
> （`ServiceOptions.AndroidPackage` / `.AndroidActivity`、
> `AdbTunnel` 的 quit.flag 路径两处、`LaunchAndroidAppAsync` 的默认参数）
> —— 拆两个包名就得让 Windows 端先探测装的是哪个，多一套状态机；
> 用户还得自己判断装哪个；协议/UI/逻辑维护两份。
> **两套设备共用 760dp 一套布局，连限定符都不用。**

### 平板侧读整个存储：`MANAGE_EXTERNAL_STORAGE` 只能用户手动开

「手机上的」页签和 PC 端「平板上的文件」里那个 `sdcard` 根，都要「所有文件访问」。
**`requestPermissions` 对它无效**（它不是普通运行时权限）——必须引导用户去
`Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION` 手动开。

* 平板 UI 顶部有提示条 + 「去授权」按钮（`openAllFilesSettings()`），
  回到界面时 `onResume` 若面板开着会刷新列表（授权后不刷新等于还是空的）；
  Android 10- 退回 `READ_EXTERNAL_STORAGE` 走 `onRequestPermissionsResult`。
* 没授权时 `FileBrowser.roots()` **不列 `sdcard`**（优雅退化，不是报错）。
* 测试想跳过手点：`adb shell appops set com.screenlink.android MANAGE_EXTERNAL_STORAGE allow`
  + 重启 App（实测生效：`浏览平板目录 sdcard: 161 项`）。

⚠️ 协议层的相对路径安全规则抽到了 `BrowsePath`（纯函数）——
`FileBrowser` 需要 `Context`，JVM 单测里造不出来，
以前那段安全逻辑**一直没能被试到**。改协议路径规则时先跑 `BrowsePathTest`。

## 四、这台机器的环境事实（省得重新查）

- 物理小主机 `Win Element M10`，**Intel N150** + 真核显（`Intel(R) Graphics`，驱动 32.0.101.7088）
- `HypervisorPresent=True` 是**本机开了 Hyper-V/VBS**，不是虚拟机
- **HVCI（内存完整性）= 1** + `testsigning=Yes` → **test-signed 内核驱动被拒**
  （`MiVerifyImageHeader` → 487 / 0xC000026C，压根不进 DriverEntry）
- 会话布局：Session 0 = 服务，Session 1 = 物理控制台（真核显，1920×1080），
  RDP 会话另开（`Microsoft Remote Display Adapter`）
- 我这个 shell 在 RDP 会话里 → 截图用 `PrintWindow(hwnd, dc, 2)`（`CopyFromScreen` 会失败），
  记得 `SetProcessDPIAware()`，否则窗口尺寸会差一个缩放倍数
- 平板上的"副屏"列表只列**代理会话**的显示器（正确）；Windows 端也已改成读健康文件的 `Displays`（2026-12-10 修，之前列的是**本会话**的，选了不生效）

## 五、虚拟 HID 驱动：血泪史 + 现状

### 三个蓝屏根因（都已修，详见 `windows/ScreenLink.VirtualHid/README.md`）

| BUGCHECK | 根因 | 修法 |
|---|---|---|
| 0x7E | `/entry:DriverEntry` 跳过 `FxDriverEntryWorker` → `WdfFunctions_01033` 为 NULL | 必须 `/entry:FxDriverEntry` |
| 0x1A | 手改 PE 头 / lld-link 产出**特性为 0 的节** → 崩在 `MiMakeDriverPagesPrivate` | 只用 MSVC+WDK，畸形包已清理 |
| 0x0A | `tools/` 下改 PE 头再 `sc create` 灌内核 | 这条路径永久废弃 |

### 为什么还要换 UMDF

即使代码对了，**开着 HVCI 的机器上内核驱动装不上**（见上）。
UMDF 2.0 驱动跑在用户态（WUDFHost.exe）：HVCI 管不到、崩了只重启宿主、**不可能蓝屏**，
而且用户态驱动只要 **attestation 签名**（不需要 WHQL）就能分发 —— 通用化的关键。

### 新驱动（`windows/ScreenLink.VirtualHidUmdf/`）—— **已经跑通**

⚠️ **路线变更（2026-12-14）**：从「UMDF 上层过滤器 + `vhf.sys` 作功能驱动」
正式改成**微软官方的 UMDF HID miniport**（`MsHidUmdf.sys` + 我们自己的 UMDF 驱动）。

为什么放弃 VHF：`vhf.sys` 服务要求连接句柄**由内核侧持有**，UMDF 进程里拿到的
`VHF_HANDLE` 过了一轮 IPC 就回绕成无效值（`0x00000000`），调用一律
`STATUS_INVALID_HANDLE`。这条路在 UMDF 里是死的，试了两轮都撞在同一处。
`MsHidUmdf` 不需要任何句柄 —— hidclass 的 IOCTL 由它直接转成 DEVICE_CONTROL
交给我们的 `EvtIoDeviceControl`，我们自己就是"设备"。

设备栈（**和微软 `hid\vhidmini2\driver\umdf2` 完全一致，别改**）：

```
Root\ScreenLinkHid            root 枚举的软件设备（Class=HIDClass）
  |- hidclass.sys             上层：HID 类驱动，向 miniport 要描述符
  |- MsHidUmdf.sys            功能驱动：把 hidclass 的 IOCTL 转成 DEVICE_CONTROL
  |- WUDFRd                  下层过滤器：宿主 WUDFHost.exe，加载我们的 DLL
  \- PDO
     => 系统里出现 HID 键盘子设备（Class=Keyboard），实例 ID
        HID\HIDCLASS\1&<hash>&<n>&0000（**不含 VID/PID**）
```

**注入链路（已验证到端到端）**：

| 环节 | 实现 |
|---|---|
| 用户态发键 | `VirtualHidInjector.SendKey` → `HidD_SetFeature(handle, buf, **9**)` |
| 设备打开 | `GENERIC_WRITE`（0x40000000）。`GENERIC_READ` / `READ\|WRITE` 一律 `err=5` |
| 设备路径 | 接口枚举（`DIGCF_PRESENT\|DIGCF_DEVICEINTERFACE`，0x12），末尾带 `\kbd` |
| 驱动收 | `IOCTL_UMDF_HID_SET_FEATURE`，`GetXferPacketToWrite(Request, **OutputBufferLength**, &packet)` |
| 投递 | `WdfRequestRetrieveOutputMemory` 拿 9 字节 → 写 `[0]=ID 0` + 8 字节报告 |
| 系统处理 | win32k 收到按键 → 翻转 NumLock → 把新 LED 状态经 `SET_OUTPUT_REPORT` 发回 |
| **验收信号** | 驱动日志 `LED 状态回传 0x00000001` ↔ `0x00000000`（跨会话、跨安全桌面都成立）|

自检命令：`MfTest.exe hidkey`（按 NumLock，看 LED 往返）、`MfTest.exe hiddrv status|install|remove|cycle`。

UMDF2 的坑（都以 `Include\wdf\umdf\<ver>` 的头文件为准）：

- 必须 `#include <windows.h>` 在 `<wdf.h>` 之前；**不能** include `<ntddk.h>`
- `EvtDeviceAdd` 返回 **NTSTATUS**，签名 `(WDFDRIVER, PWDFDEVICE_INIT)`
- `WdfDriverCreate` 是 **5 参数**（多 DriverAttributes）
- `WdfDeviceInitSetFileObjectConfig` 返回 **void**
- 没有 `DeviceGetContext` 宏 → 用全局结构体
- **入口点必须是 `DllMain`**（UMDF2 是主机进程加载的 DLL）；
  `FxDriverEntryUm` 只导出供 `WUDFHost` 用 `GetProcAddress` 调
- 导入库：`WdfDriverStubUm.lib`（`Lib\wdf\umdf\x64\<ver>\`）+ **`ntdll.lib kernel32.lib`**（没有 CRT）
- INF 关键行：`Include = MsHidUmdf.inf, WUDFRD.inf` +
  `Needs = MsHidUmdf.NT, WUDFRD_LowerFilter.NT`（我们的驱动是**功能驱动**，
  `WUDFRd` 是**下层过滤器** —— 和 VHF 时代的上下关系正好反过来）

INF 的四个 UMDF 策略**一个都不能少**（少了 MsHidUmdf 的请求根本到不了我们）：

| 策略 | 为什么必须 |
|---|---|
| `UmdfKernelModeClientPolicy=AllowKernelModeClients` | MsHidUmdf 是**内核**驱动，它的请求默认被框架拒掉 |
| `UmdfMethodNeitherAction=Copy` | HID 的 IOCTL 全是 `METHOD_NEITHER`；这也是 `WdfRequestRetrieveInput/OutputMemory` 能拿到真实副本的前提 |
| `UmdfFileObjectPolicy=AllowNullAndUnknownFileObjects` | 从 hidclass / MsHidUmdf 转发来的请求可能**没有** WDFFILEOBJECT |
| `UmdfFsContextUsePolicy=CanUseFsContext2` | 同上，file object 上下文 |

其它已验证的坑：

- **`inf2cat` / `makecat` 在这台机器上都是坏的** → 用
  `New-FileCatalog -CatalogVersion 2` + `signtool /pa` 生成并签名 catalog
- INF 文件名**全小写** `screenlinkhidumdf.inf`：Windows 把 INF 发布到 DriverStore 时存成小写，
  catalog 成员名必须对得上（否则 0xE000024B "INF file hash is not present in catalog"）
- **INF 必须纯 ASCII + CRLF**（中文注释 + LF 会让 SetupAPI 报 `0xE0000228`）；
  `Include` / `Needs` 是**单值键**，多个值要写成一行逗号分隔
- **`IOCTL_UMDF_HID_READ_REPORT` 不存在**：MsHidUmdf 只转换带内嵌指针的那几个
  （GET/SET_FEATURE、SET_OUTPUT_REPORT、GET_INPUT_REPORT），`READ_REPORT` 原样透传
  → 只 `case IOCTL_HID_READ_REPORT`
- **SET_FEATURE 的 report id 在 `OutputBufferLength` 里**（UMDF 不允许读输出缓冲区）；
  用 `WdfRequestRetrieveOutputMemory` 取它必然 `0xC0000023 STATUS_BUFFER_TOO_SMALL`
- **所有报告都带 1 字节 report ID 前缀**（描述符里没有 Report ID 指令也一样）：
  `InputReportByteLength=9` / `FeatureReportByteLength=9` / `OutputReportByteLength=2`。
  所以 `HidD_SetFeature` 必须传 **9** 字节（传 8 → `err=87`），
  驱动投递时也要在 `[0]` 写 ID 0、报告从 `[1]` 开始
- **描述符里 `0x19,0xE0,0x00` / `0x29,0xE7,0x00` 多写那两个 `0x00` 会被当成独立 main item**
  → hidclass 解析出的 `FeatureReportByteLength` 变成 **0**，`SetFeature` 直接被拒 `err=1`
- **`DriverVer` 不递增 = 静默装不上**：`UpdateDriverForPlugAndPlayDevices` 会打印成功但
  DriverStore 里留着旧 DLL（症状：改完描述符 caps 还是老值）。
  `build-umdf.ps1` 每次构建自动递增（`1.0.<自 2026-01-01 的天数>.<当天秒数/2>`）
- `.rgs` 必须纯 ASCII（见上面第 5 条）
- **UMDF 版本必须钉 2.23**：本机 INF schema 只到 2.23（WDK 装了 2.35 不算数）。
  写高了 → `WUDFHost` 加载 DLL 后立刻 `0xC0000005`（绑函数表时 `call [r9+rax]` 调到空指针），
  设备报 `CM_PROB_FAILED_ADD` / `0xC0000701`。
  `setupapi.dev.log` 里那条 `! Using WDF schema version 2.23 when section requires version 2.35`
  是**警告**，极易忽略。`build-umdf.ps1` 有 `-UmdfVersion`（默认 2.23），
  编译完**自动把 INF 同步成同一版本**，杜绝漂移
- UMDF2 编译：`/utf-8 /Od /GS-`，**`/OUT:` 必须放在 `/link` 后面**（cl 自己会吞掉它）
- 驱动里自己实现 `memset`/`memcpy`（这机器的 WDK 缺 `api-ms-win-crt-runtime-l1-1-0.lib`），
  记得 `#pragma function(memset, memcpy)` 防止编译器把循环优化成对自身的递归调用
- **查 UMDF 驱动的崩溃，先看 WER 的 `Report.wer`**，别只看事件日志：
  `%PROGRAMDATA%\Microsoft\Windows\WER\ReportArchive\AppCrash_WUDFHost.exe_*\Report.wer`
  里的 `Sig[3]`（故障模块）+ `Sig[7]`（异常偏移）直接给出崩在哪一行反汇编，
  比任何日志都准（`dumpbin /disasm` 对着偏移一看就知道是哪次间接调用）
- **UMDF 服务键的位置**：`HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\<名>`，
  **不在** `HKLM\SYSTEM\CurrentControlSet\Services` 下。查错地方会得出"键没建起来"的错误结论

### 装 / 卸驱动的唯一入口：`VirtualHidDriverInstaller`

**不要再写"把 vhf 目录拷过去"就算装好了** —— 那是"文件在位、设备节点没建、
驱动没进 DriverStore"，表现就是界面上永远"未安装"。

`windows/ScreenLink.Windows.Core/Input/VirtualHidDriverInstaller.cs` 把
devcon `cmdInstall` 的两步（源码在 `setup\devcon\cmds.cpp`）直接搬了过来：

1. `SetupDiGetINFClass` → 从 INF 读 Class GUID + 类名
2. `SetupDiCreateDeviceInfoList` + `SetupDiCreateDeviceInfo` +
   `SetupDiSetDeviceRegistryProperty(SPDRP_HARDWAREID)` +
   `SetupDiCallClassInstaller(DIF_REGISTERDEVICE)` → 建 `Root\ScreenLinkHid`
3. `UpdateDriverForPlugAndPlayDevices`（`newdev.dll`）→ 发布进 DriverStore 并绑定

**为什么不用 devcon**：它不是系统自带工具（要再分发 ~1 MB，WDK 授权也限制），
而且绿色版（`UP\Windows`）里根本没有它。

调用的三个地方（都走同一份代码）：

| 入口 | 怎么调 |
|---|---|
| 界面「输入注入」卡片 | 「安装驱动」按钮 → `InstallAsync`（未提权会弹 UAC 拉起 `--install-hid-worker`）|
| 安装器（Inno Setup） | `CurStepChanged` 里 `ScreenLink.exe --install-hid-worker`（安装器本来就在管理员下，不弹 UAC）|
| 诊断工具 | `MfTest.exe hiddrv install` / `remove` / `cycle` |

卸载同理（`--install-hid-worker --remove`）：**先删 HID 键盘子设备、再删 root 父设备、
最后删 DriverStore 包**（顺序反了包删不掉，设备还在用）。

### 卸载链路的四个坑（每一条都实测踩过）

| 坑 | 症状 | 修法 |
|---|---|---|
| **DIF_REMOVE 前没设参数** | `SetupDiCallClassInstaller` 直接失败（`0xE0000231`，看着像"设备不可移除"，其实是参数没给） | 先 `SetupDiSetClassInstallParams(SP_REMOVEDEVICE_PARAMS)`，`Scope=DICS_FLAG_GLOBAL`，再 CallClassInstaller |
| **父设备上有 HID 子设备** | 对 `ROOT\HIDCLASS\0000` 调 DIF_REMOVE 被 PnP 否决 | **先删 `HID\HIDCLASS\1&xx&0`（键盘子设备），再删父设备**（`devcon remove` 也是这个顺序） |
| **`pnputil /delete-driver <原始名>`** | "指定的文件不是安装的 OEM INF" —— 它只认**发布名** `oemXX.inf` | 改用 `SetupUninstallOEMInfW(oemXX.inf, SUOI_FORCEDELETE)`；找发布名按 **INF 文件内容**匹配（每份 oemXX.inf 是原 INF 拷贝，含硬件 ID），别解析 `pnputil /enum-drivers` 的文本（中文系统是 GBK） |
| **`Remove()` 无条件返回成功** | 界面显示"已卸载"、设备还在跑（用户以为卸掉了，实际什么都没做） | 结束前重新探测 `IsDevicePresent()`，还在 → `DeviceRemoveFailed` + 详情 |
| **`DIF_REMOVE` 偶发失败把设备搞成半坏状态** | `hiddrv cycle` 卸载步失败 → HID 子设备被删掉、父设备 `ROOT\HIDCLASS\0000` 还在且 `Status: Started`，但 `hidlist` 枚举到 0 个接口、`IsAvailable=False`（`hidkey` 直接报"先把驱动装上"）。此时 `hiddrv remove` / `devcon disable` / `devcon remove` **全部失败**（`0xE0000231 = ERROR_DEVINST_NOT_DISABLED`），因为 WUDFHost 还持着 DLL 句柄 | **只终止加载了我们 DLL 的那个 WUDFHost 进程**（`tasklist /m` 找含 `screenlinkhidumdf.dll` 的 PID；本机实测是 8228，另一个 14108 是 RDP display 的，**别杀**）→ 设备自动重新枚举、子设备回来、新宿主起来 → `hidkey` 恢复通过。比"重启整机"温和得多，也比重装驱动可靠 |

另：**`SetupDiCreateDeviceInfo` 的参数顺序** —— `(HDEVINFO, DeviceName, ClassGuid*, Description, hwndParent, flags, SP_DEVINFO_DATA*)`，
`DeviceName` 是 **INF 里的 ClassName**，不是硬件 ID；硬件 ID 是下一步
`SetupDiSetDeviceRegistryProperty(SPDRP_HARDWAREID)` 才设的。参数错位时
`err=0xE0000201 ERROR_DEVINST_ALREADY_EXISTS`（极具误导性），而且只有
"设备节点已存在 → 走 update 分支"的机器才掩盖得住，干净的机器第一次装必挂。

`DriverVer` 不递增时 DriverStore 里会**攒多份** `oemXX.inf`（每构建一次一份），
卸载按内容匹配能一次全抓到。

### 两个常被搞错的 API 细节

- **`CM_Get_DevNode_Status` 返回 `CONFIGRET`（ULONG），`0 = CR_SUCCESS`** ——
  声明成 `bool` 的话 Marshal 把 0 翻成 `false`，"驱动好好的"也会被判成"没加载"。
- **`DN_DRIVER_LOADED` 是 `0x00000002`**（`0x00000800` 是 `DN_MOVED`）。
  判断"驱动活了"要 `DN_DRIVER_LOADED | DN_STARTED (0x8)` 且 `problem == 0`。
- **`SetupDiGetClassDevs(HIDClass, DIGCF_PRESENT)` 找不到 mshidumdf 的设备**：
  父设备 `ROOT\HIDCLASS\xxxx` 的硬件 ID 是 `Root\ScreenLinkHid`（按这个找），
  子设备 Class=**Keyboard**（不是 HIDClass，按类过滤会漏）。
  判"是不是我们的"只能靠 `HidD_GetAttributes` 的 VID/PID。
- **打开 HID 设备用 `GENERIC_WRITE`**：`GENERIC_READ` / `READ|WRITE` 一律
  `err=5 ACCESS_DENIED`（读"启动键盘"要 `INJECT_EVENTS` 那类特权）。
  `HidD_SetFeature` 只需要写。


## 六、协议与关键实现备忘

### ⚠️ 安全基线（2026-12-10 全面审计后）

一次完整的安全/可靠性/性能扫描（两端各 3.6 万行）发现并修掉了这些问题。
**新写代码时下面每一条都要照着做** —— 复发一次的代价很高。

#### 1. 协议层身份认证（**已修，v2 配对码**）

> 2026-12-12：v1 → v2，网络链路必须过配对认证。**强制升级**，两端必须同时更新
> （`Hello.version != 2` 直接 `AuthFail(BAD_VERSION)`，没有降级）。

v1 是什么状况（留作背景）：`Hello` 只有 version + flags，没有 token / 密钥。
配合 `TcpListener(IPAddress.Any, 5000)` + 防火墙 `profile=any`，
**局域网里任意主机**都能连上，然后：
注入键盘鼠标 → 锁屏 → 发 `RemoteLogon` 拿凭据 → 浏览共享目录 → 往磁盘写文件。

现在（v2）：

| 项 | 做法 |
|---|---|
| 谁要认证 | **只看对端地址**：USB（adb forward，回环 + 电脑连进来）免认证；其余一律要 |
| 凭据 | Windows 生成 6 位配对码，平板首次输一次，之后存派生的 `K` |
| 密钥 | `K = PBKDF2-HMAC-SHA256(码, deviceId‖"ScreenLink-Pair-v1", 600k, 32B)`，只跑一次 |
| 每连接的证明 | `macW`/`macA` = HMAC-SHA256(K, 前缀 ‖ deviceId ‖ nonce)，nonce 每条连接都换 |
| 失败 | `AuthFail`(0x27, 双向) + 关连接；老版本明确报"版本不匹配" |

**新写代码 / 改协议时必须守住的三条**：

1. **认证通过前丢弃一切业务消息**（只放行 `Hello` / `AuthFail`）。
   `StreamConfig` / `VideoFrame` / `FileBegin` 这些分支以前没有闸门 ——
   不堵住的话，对端不发 `Hello` 直接推帧就能出画面，认证等于没有。
2. **判"是不是 USB"只能看对端地址，不能看配置**。`LinkMode=auto` 时插线走 USB、
   拔线走 WiFi，而监听口一直开着 → 按配置判会放行真实的网络链路。
3. **"密钥对不上" ≠ "有人在猜码"**。只有用户亲手输入的码被验错才计数限速；
   库里那把旧密钥对不上不计数（否则电脑 1~5s 的重连会在 40 秒内硬锁 15 分钟，
   把正在读码输码的用户锁在外面 —— 实测踩过）。

> ⚠️ **仍然挡不住"抓包 + 离线穷举"**：6 位数字约 20 bit，抓到一次握手就能离线跑
> `1e6 × PBKDF2` 算出配对码。这是 6 位数字方案的固有上限。
> 根治要上 **TLS / PAKE（SPAKE2 / CPace）**，属于后续工作。
> 在那之前：**网络模式的安全边界仍然是"同一个局域网"**，
> 配对码只是把"任何连得上的人都能进"提高到"知道码的人才能进"。
>
> 细节见 `docs/PAIRING-PLAN.md`（威胁模型 / 验收矩阵）、
> `docs/PROTOCOL.md`「配对认证」一节（payload 布局 / 时序）。
> 跨语言一致性自测：`MfTest.exe auth`（Windows）+ `LinkAuthTest.kt`（Android）。

#### 2. 列表类消息的 count 必须限幅（已修）

`count` 是对端直给的 u32。`ArrayList<SessionEntry>(count)` 会**预分配** count 个槽位
→ count = 0x7FFFFFFF 直接 **OutOfMemoryError**。

⚠️ **OOM 是 `Error` 不是 `Exception`** —— `catch (e: Exception)` **抓不到** →
异常穿透 accept 线程 → 接收循环永久终止；而 `serverRunning` 标志还是 true，
所以 `startServer()` / `resumeListening()` 都认为"一切正常"而不重启
→ **一条畸形帧就能让投屏永久失效，只能杀进程**。

两处都要改：
- 协议层限幅（Android `MAX_LIST_ENTRIES=4096` / `MAX_BROWSE_ENTRIES=100000`）
- **`catch (e: Throwable)`**（Android `acceptLoop`）—— 光限幅不够，
  别的 Error 也得有兜底

自测：`android/.../MalformedFrameTest.kt` + `tools/malformed-frame-test.py`
（真机发畸形帧 → 验证 accept 线程还活着 → 再连一次）。

#### 3. 对端给的文件名必须净化（已修）

`Path.GetFileName()` **挡不住**这些（实测）：

| 名字 | 后果 |
|---|---|
| `..` | `Path.GetFileName("..")` 原样返回 → 写进**接收目录的上一层** |
| `NUL` | 写进**空设备**：Move 成功、磁盘上**没有文件**，还照样回 Ack 说成功 → 静默丢文件 |
| `CON` / `COM1` | 同上（Windows 保留设备名） |
| `NUL.txt` | 设备名部分是 "NUL"（Windows 去掉**所有**扩展名后比对）→ 一样中招 |
| 含 `\n` | **日志伪造** + UI 文本伪造 |
| `:` `*` `?` `<` `>` `\|` | NTFS 非法字符 → 落盘抛异常 → 文件永远停在 `.part` |
| 超长名 | 同上 |

→ 两端各有一份**规则必须一致**的实现：
`windows/.../Transport/SafeFileName.cs` 和 `android/.../SafeFileName.kt`。
自测：`MfTest.exe fnamefix`（Windows）+ `SafeFileNameTest.kt`（Android）。

#### 4. 配置目录的 ACL 是安全边界（已修）

`%ProgramData%\ScreenLink` 原本继承 `%ProgramData%` 的
`BUILTIN\Users:(I)(CI)(WD,AD,WEA,WA)` —— **普通本地用户可写 + 可建子目录**。
而这个目录就是**界面 ↔ 代理的 IPC 通道**，代理是 **SYSTEM 身份**。

→ 任何本地用户能让 SYSTEM 身份的代理去读**任意本地文件**并发到网络上。

修法（`ConfigDirectoryAcl`）：
- **断开继承**，写权限只给「当前登录的用户」（+ SYSTEM / Administrators）
- ⚠️ **必须跟着登录状态动态重算**（服务每 5 秒看一次，用户集合变了才改）
  —— 服务启动时可能还没人登录，那时按空列表收紧会让界面写不进去，
  整个应用看起来像坏了
- 改 ACL 失败**必须保持原状**（ACL 改坏比留个提权原语更糟）

另一半也修了：`FileTransferChannel` 把请求 JSON 里的 `Id` 直接拼进文件路径
→ `id = "..\..\..\..\Windows\Temp\pwned"` 能让**回执写到配置目录之外**
→ 现在 `SafeId()` 只放行 32 位十六进制。
（⚠️ 这里的 4/4 逃逸**无法**再用 `MfTest.exe ipc` 复现 —— 那个探针已经改成
调真实的 `BrowseResultPath()`，现在必须报"全部在目录内"。它早先自己重写了一遍
拼接逻辑，等于在测修复前的代码，无论真实代码修没修都会报"4/4 逃逸"。）

#### 5. 凭据处理

- **登录密码逐字符进日志**（已修）：`BufferCredentialKey` 记的是用户在
  Windows 登录框里敲的密码 → 现在只记 vk 和"已缓冲几个字符"。
  普通按键路径的前 8 个字符同理（用户在密码框里刚开始输入就中招）。
- **明文进注册表且失败路径永不清理**（已修）：
  `WriteAutoLogon` 把密码写进 `HKLM\...\Winlogon\DefaultPassword`（明文！）。
  以前服务里 `ClearAutoLogonCleanup()` 是**无条件**先执行的
  → 「密码输错」这条路上标记被消费掉，密码**永远留在注册表**。
  现在：登录成功才清；失败保留标记但 10 分钟后无条件清（`AutoLogonCleanupAge()`）。
- 密码走 **stdin** 不进命令行（`CredentialTyper`）—— 这条原来就是对的，别改坏。
- 远程登录对话框现在加 `FLAG_SECURE`（否则截屏 / 最近任务缩略图会拍到明文密码）。

#### 6. 调试后门不能留在生产构建（已修）

`MainActivity` 是 `exported=true`（LAUNCHER 必须），而它会处理 intent 里的
`--ez cad true`（发 Ctrl+Alt+Del）和 `--es text "..."`（注入文本到 Windows），
**不校验调用方** → 平板上**任意 App** 都能往 Windows 注入输入。

→ 现在用 `BuildConfig.ALLOW_DEBUG_TRIGGERS` 门控，release 构建为 `false`
（`build.gradle.kts` 里要开 `buildFeatures { buildConfig = true }`）。

#### 7. 其它已修的可靠性问题

- **接收无大小上限** → 对端可写满磁盘。两端都加了上限（4GB）+ 剩余空间预检。
- **`.part` 文件永不删除**（Android）：新的 `FileBegin` 只 close 旧流、没删文件，
  路径又被覆盖 → 旧 `.part` **永远不会被删**（连断线时的 finally 都救不回）。
  而这些文件被列表逻辑**主动隐藏** → 用户看不到也删不掉 → 无感占满存储。
- **发送端取流在锁外**（Windows `SendMessageAsync`）→ 等待期间连接被处置
  → 往已释放的流上写。→ 取流移到锁内。
- **接收循环读字段 `_stream` 而非快照** → 新旧连接抢字节。
  → 循环内用本地快照。
- **监听器不释放**（Windows `StopAsync`/`DisposeAsync`）→ 端口不释放 +
  被 accept 的 TcpClient 泄漏。→ 加 `StopListener()`。
- **`adb` 网络设备序列号带冒号**（`192.168.1.5:5555`）→
  `Split(':')` 切分错误 → **adb 转发永远不清理**（僵尸转发）。
  → 用 `LastIndexOf(':')`。
- **>4GB 文件大小被 `(uint)` 静默截断**（5GB → 1852400174）→ 对端以为自己收到 1.7GB。
  → 发送前明确拒绝（协议字段是 u32，改宽度要两端同时改）。
- **`SharedFolderBrowser.Resolve` 被 junction/symlink 绕过**：
  `Path.GetFullPath` 只做**词法**规范化，**不解析 reparse point** ——
  共享目录里放一个指向 System32 的 junction 就能列出并下载它。
  → 补了 `HasReparsePoint()`（逐段查 `FileAttributes.ReparsePoint`）。
  ⚠️ 那个文件原来的注释写着"canonical 比前缀能挡符号链接"，是**错的**，已改。
- Android `BootReceiver`：以前 `exported=true` 且带 `QUICKBOOT_POWERON` /
  `com.htc.*` —— 这两个**不是系统保护广播**，任意 App 都能显式发 →
  在用户不知情时把服务拉起来（= 打开 0.0.0.0:50000）。
  → `exported=false` + 只留 `BOOT_COMPLETED`（系统保护广播照样送）。
- Android `WAKE_LOCK`：声明了但全项目一处没用 → 删掉。
- Android `allowBackup`：`true` → `false`（备份会带走 SAF 目录 URI、
  Windows 主机 IP、接收目录里的文件）。

### 自测命令

```powershell
MfTest.exe fname      # 文件名注入的边界值（哪些能逃出去）——演示修复**前**的行为
MfTest.exe fname4     # NUL 的真实后果（Move 成功但磁盘没文件 + 回 Ack）
MfTest.exe fnamefix   # 净化后的效果（22 个用例全过）
MfTest.exe ipc        # id 净化后能否越界（调真实 BrowseResultPath，须报"全部在目录内"）
MfTest.exe shloop     # 反向浏览回环
python tools\malformed-frame-test.py <平板IP>   # 畸形帧打不死 accept 线程
```

### ⚠️ 自测**必须调真实代码**，不能自己重写一遍逻辑

`MfTest.exe ipc` 曾经踩过这个坑：探针自己用 `Path.Combine(configDir, prefix + id)` 拼路径
再判断会不会逃出去 —— 那正是**修复前**的实现。结果无论 `SafeId()` 修没修好，
它都稳定输出「❌ 4/4 逃逸」，把一个已经修好的漏洞报成没修，还写进了 AGENTS.md。

**规则**：

- 探针/测试必须引用**生产代码里那个函数**（`FileTransferChannel.BrowseResultPath`、
  `SafeFileName.Sanitize`、`SharedFolderBrowser.Resolve`…），不能复制一份逻辑过来测。
- 例外：`fname` / `fname4` 这种**故意演示"修复前行为"**的探针可以自己写 —— 但注释和
  AGENTS.md 里必须明说"这是修复前的样子"，别让人当成回归测试去跑。
- 写完探针先问一句：**如果我把生产代码的修复 revert 了，这个探针会失败吗？**
  不会 → 它测的不是生产代码。

## 六之二、协议实现备忘（续：文件传输 / 广播 / 自测）

- 协议：`docs/PROTOCOL.md`（消息类型、Status 位、RemoteLogon/DisplayList 布局）
- `RemoteLogon(0x1C)`：**u16 长度 + 紧跟数据、无填充**（C# 与 Kotlin 两端必须一致）
- `DisplayList(0x1D)` / `SelectDisplay(0x1E)`：副屏选择
- `RequestDisplayList(0x26)`：平板请求 Windows **重新枚举**显示器（点「扫描」时发）
  - Windows 界面点「扫描」= 写 `rescan-displays.flag`，Agent 轮询取走即删
  - 列表**必须来自代理会话**（`agent-health.txt` 的 `Displays`），不能由界面自己枚举
  - ⚠️ FlatList/RadioGroup 重建时先 `clearCheck()`：`removeAllViews()` 不清
    `mCheckedId`，`check(sameId)` 会直接 return → 列表刷新后选择凭空消失
- `StreamConfig` **末尾**追加了 `displayIndex:i32`（老平板读完 title 就结束 → 兼容）。
    Windows 用它如实上报"现在投的是哪块屏"，平板据此纠正自己的勾选。
    ⚠️ 序号随 `CaptureTarget.DisplayIndex` 走，`Target` setter 会同步
    `SelectedDisplayIndex` —— 别在别处单独设那个字段，
    代理走 `CaptureTargetFactory` 建目标时**不会**经过任何额外赋值点。
- 跨语言字节一致性测试：`android/app/src/test/.../DisplayListCrossLangTest.kt`
  （用 `MfTest.exe displayhex` 导出的真实字节做断言）
- **手填地址支持 `host:port`（2026-12-10）**：跨网段常做端口转发，目标端口不是 5000。
  两端各有一份**规则必须一致**的解析器：`windows/.../Transport/HostPort.cs`
  和 `android/.../net/HostPort.kt`。
  - 端口非法（0 / >65535 / 非数字）→ **整条按主机处理**、用默认端口，不静默截断
  - 裸 IPv6（多个冒号）没有端口，带端口必须写 `[fe80::1]:6000`
  - 自测：`MfTest.exe hostport`（19 用例）+ `HostPortTest.kt`（11 用例，同一批输入）
  - 「测试连通性」必须探**真正要连的那个**端口，否则用户看到"能连通"却连不上
  - `tools/port-forward-test.py <平板IP> [中继端口]` 可造一个非 5000 的中继做端到端验证
    （已实测：`WifiHost=127.0.0.1:7000` + `adb forward tcp:7000 tcp:50000`
    → Agent 日志「开始推流（WiFi 127.0.0.1:7000）」）
- **端口常量只写一处**：`android/.../protocol/Ports.kt` 的 `ProtocolPorts.TCP`（5000）
  / `.DISCOVERY`（5001）。Android 端以前 `5000` 散在 4 个文件里
  （`ScreenLinkService.PORT` / `HostPort` 的兜底 / `HistoryEntry.display()` 默认参数 /
  `SessionSummary.address`），改端口漏一处 → 「连得上但界面显示另一个端口」。
  现在这些位置全部引 `ProtocolPorts`（`PortsTest.kt` 钉死数字）。
  ⚠️ 必须和 Windows 端 `ServiceOptions.Port` / `.DiscoveryPort` 一致 —— 两端没有共享代码。
- **文件传输（2026-12-09 上线）**：`FileBegin(0x1F)` / `FileChunk(0x20)` / `FileEnd(0x21)` / `FileAck(0x22)`，
  payload 布局：`FileBegin = nameLen:u16 + name:utf8 + totalSize:u32`（无填充）；
  `FileChunk` = 原始字节；`FileEnd` = 空；`FileAck` = `savedPathLen:u16 + savedPath:utf8`（无填充）。
  复用同一套类型，靠"谁先发 Begin"决定发起方（PC→平板 / 平板→PC 共用）。
  分块大小 `FileChunkSize = 256 * 1024`（C# `ProtocolCodec`，Android `ScreenLinkService.FILE_TRANSFER_CHUNK_SIZE`）。
- **reqId（2026-12-09 加）**：`FileBegin` / `FileAck` 的 payload **末尾**可选跟
  `reqIdLen:u16 + reqId:utf8`。用户手动发送 = 空串（字节数与老格式一样）；
  PC 请求下载 = 带上 id，平板原样带回。
  ⚠️ **必须放尾部**：老版本平板按 `savedPathLen + savedPath` 解析，
  放前面它会把 reqId 长度当成路径长度 → 乱码路径。
- **浏览文件是双向的（2026-12-10 改）**：`FileListReq(0x23)` / `FileListResp(0x24)` / `FileGetReq(0x25)`
  现在是**双向**协议 —— 早先只有「PC 浏览平板」（PC 发请求、平板回包），
  平板收到 `FileListResp` 直接丢弃。现在平板也会发请求去看电脑的共享目录，
  所以**两端都必须既会发也会收**（C# 加了 `RemoteBrowseRequested` 事件、
  Kotlin 加了 `parseFileListResp` / `Listener.onPcList`）。
  下载 / 上传复用 `FileBegin/Chunk/End`（带 reqId）。
  - 路径一律**相对路径**，空 = 根。**不要传绝对路径**
    （Android 11+ 读不到，PC 也不该依赖平板的存储布局）。
  - 任何一段是 `..` / 含斜杠 / 空段 → 整条拒掉（跨端输入不可信，否则能爬出 App 目录）。
  - 平板端根：`sdcard`（整个存储，需 `MANAGE_EXTERNAL_STORAGE`）/ `recv` / `saf`；
    Android 侧实现见 `FileBrowser.kt` + `BrowsePath`（纯函数，可单测）。
  - PC 端根：`share0` / `share1`…，来自设置里配的共享目录，
    **平板看不到盘符**（`SharedFolderBrowser.Roots()` 只暴露 id + 显示名）。
- **平板浏览电脑文件（2026-12-10 新增，反向浏览）**：
  - **共享目录由用户在 Windows 设置页手动指定**（「共享目录」卡片：`FolderBrowserDialog`
    选文件夹，拒绝整盘根 —— 免得一条配置把 C:\ 全摊出去），存 `screenlink.json` 的
    `SharedFolders: string[]`。默认空 = 平板看不到任何东西（界面上会提示「电脑还没配共享目录」）。
  - `SharedFolderBrowser`（`windows/.../Transport/SharedFolderBrowser.cs`）是**安全边界**：
    `Roots()` / `List()` / `Open()` / `Resolve()`。`Resolve()` 做 canonical 路径
    **前缀比对**，不能只靠协议层拒 `..`（符号链接 / 大小写 / `C:\a\..\..\b` 都能绕过）；
    **越界和「不存在」返回同一个结果**（不区分，避免探测路径存在性）。
  - 收包：`LinkSession` 的接收循环里 `FileListReq` / `FileGetReq` → `RemoteBrowseRequested`；
    `LinkSessionRunner` 转发时带上 `PrimaryId` / `peer.Id`（广播下副屏也能浏览），
    回包必须回**发起的那条链路**。
  - 发包：`SendFileListRespAsync(reqId, relPath, roots, entries, targetId)`、
    `SendFileFromStreamAsync(name, size, stream, reqId, targetId)`（流式）。
  - Agent 侧：`runner.SharedFolders` 初始化 + `RemoteBrowseRequested` 处理器
    **在线程池里跑**（`Task.Run`），否则列几千个文件的目录会卡住整个接收线程。
  - **共享目录配置变更实时生效**：`ApplyConfigChanges` 里 `SequenceEqual` 比内容 →
    重建 `SharedFolderBrowser` + 打日志「配置变化：共享目录 → …」，不用重启 Agent/平板。
    ⚠️ `last.SharedFolders` 必须**深拷贝**（`.ToList()`）：`last` 是同一份加载出来的对象，
    直接赋引用的话每轮比较永远「相等」，配置改了发现不了。
  - 平板 UI：文件面板**第三个页签**「电脑上的」（`btnTabPc`，`filesTab = 2`）。
    根层把 `Roots` 当可点的目录行渲染（`RelPath = root.Id`）；
    点文件 = `requestPcFile(相对路径)` → 落到平板接收目录 → 「电脑发来的」页签能看到。
    按钮文案是「下载到平板」（不是「发送到电脑」，那是反的）。
    连点「上一级」会并发多个请求 → 用 `filesPcReqId` 丢弃过期回包。
- PC → 平板触发（2026-12-10 改版）：Windows 托盘右键 →「文件传递…」独立窗口
  （`FileTransferWindow`）选文件/拖拽 → 写 `%ProgramData%\ScreenLink\file-send-request.json`；
  Agent 每 1s 轮询、取走即删，逐个发并用 `FileTransferReporter` 把进度写进
  `file-transfer.json`（界面每 500ms 读，进度 200ms 节流，先 `.tmp` 再改名）。
  旧的 `send-file.flag`（一行路径）仍兼容。
- 平板 → PC 触发：顶栏「文件」按钮 → 文件传递面板（`filesPanel`，760dp 浮层，**三个页签**：
  「电脑发来的」= `getExternalFilesDir(null)`；「手机上的」= SAF `ACTION_OPEN_DOCUMENT_TREE`
  + `takePersistableUriPermission`，有「所有文件访问」时还能看整个存储；
  「电脑上的」= 反向浏览，见上）→ 点一条走 `sendLocalFileToWindows` / `sendFileToWindows`
  → 等 Windows `FileAck` → `Listener.onFileSent`。
  ⚠️ 「选其他文件…」按钮在「电脑上的」页签里要**隐藏**（那个按钮是给本地文件用的）。
- **PC 浏览平板文件**：同一个「文件传递」窗口里的「平板上的文件」区域。
  界面写 `file-browse-request-<id>.json`，Agent 取走后发协议消息，
  结果写回 `file-browse-result-<id>.json`（**每个请求一个文件**，共用一个会互相覆盖）。
  结果里的 `ErrorCode` 机器可读（`not_connected`/`timeout`/`io_error`），界面据此选本地化文案。
  - ⚠️ **根目录那一层的内容在 `Roots` 里，不在 `Entries` 里**。界面只渲染 `Entries`
    的话，PC 端看到的是「这个文件夹是空的」→ **点不进任何目录，浏览功能等于不可用**。
    现在根层把 `Roots` 渲染成可点的目录行（`RelPath = root.Id`，即 `recv` / `saf`）。
  - ⚠️ 列表行必须用 `Button`，不能是 `Border` + `MouseLeftButtonUp`：
    `Border` 不可聚焦、没有 `InvokePattern` → 键盘和读屏软件都点不到，
    自动化（UIA）也驱动不了（本轮就是靠改成 `Button` 才测通整条链路）。
- **大文件必须流式（双向）**：平板侧 `streamToWindows` 边读边发（不整文件进 List<ByteArray>），
  且必须用 `LinkSession.sendFrameBlocking` —— 普通 `sendFrame` 队列满（256）时会丢最旧的帧，
  对视频只是闪一下，对文件就是**坏文件还被回 Ack**。Windows 侧 `LinkSession` 接收也是
  边收边写 `%TEMP%\screenlink-recv-*.part`，`FileTransferReceived` 交的是**临时文件路径**
  （不是 `byte[]`），Agent 负责移进接收目录（同卷 rename，跨卷退回复制）+ 删临时文件。
  目标文件重名时自动加 ` (1)`，不覆盖。
- 发送侧不要在主线程调：`sendFileToWindows` / `sendLocalFileToWindows` 都是阻塞式，
  Android 的 `sendFromPanel` / `sendUriInBackground` 放到后台线程；发出后等 `FileAck`
  有 120s 超时（`FILE_ACK_TIMEOUT_MS`），对端不回就复位 `fileTransferActive`，
  否则文件面板会一直卡在「传输中」再也发不出东西。
- **发送前必须确认链路已连接**（界面 + Agent 各确认一次）：
  界面看健康文件里的 `LinkConnected`（为此专门加的字段 —— 光看 `Transport` 不行，
  代理在等设备接入时常驻着，那时 `Transport` 也是空串）；
  Agent 在 `SendFilesAsync` 里再确认一次（两边隔了最多 1s，平板可能刚好在这秒掉线）。
  不确认的话就是「把文件发给空气」：文件被标记成已发，平板其实什么都没收到。
- **回环自测**：
  - `MfTest.exe ftloop 8` —— 两个真实 `LinkSession` 走 loopback TCP 互传，
    逐字节比对 + 验临时文件不残留；末尾还有一条**回归用例**：
    「PC 发过一次之后，平板再发过来」（守着下面那个方向判定的 bug）。
  - `MfTest.exe ftbrowse` —— 浏览协议自测。模拟端用**裸 TcpClient**（不是 LinkSession），
    故意独立解析一遍字节布局 —— 两端都用 LinkSession 的话，
    写错了也会"自己对自己通过"，测不出问题。
  - `MfTest.exe shloop` —— **反向浏览**（平板读电脑）自测。流程：模拟平板连上 →
    先读掉 PC 的 `Hello` 并回 `HelloAck`（⚠️ 不握手的话 `LinkSession` 的 `_stream`
    还没挂上，发请求会「链路未连接」，而且读到的第一帧是 `Hello` 不是 `FileListResp`）→
    列表根 / 进子目录 / 下载逐字节比对 / 越界路径被拒 / 绝对路径被拒。
    模拟端同样是**裸 socket 独立解析**。
  - `MfTest.exe browsehex` —— 导出 `BuildFileListResp` 的**真实字节**，
    喂给 Android 的 `FileListRespCrossLangTest`（和 `displayhex` 一个路子）。
    改了 `FileListResp` 布局必须重跑这个、把测试里的十六进制换掉。
- ⚠️ **收到 `FileBegin` 一定意味着「对端是发起方」**。
  早先 C# 端用「我是不是发起方」的标志判断方向，而那个标志**从不复位** ——
  于是「电脑发过一次文件之后，平板再发过来的文件会被静默丢弃**
  （不建临时文件 → 不触发事件 → 文件没了，日志里也看不出异常）。
  现在一律按接收方处理，`ftloop` 的回归用例守着这条。
- ⚠️ **同一时刻只允许一个文件传输**：协议没有传输 id，两个方向交叉时
  两边的 Chunk 会互相串到对方的文件里 —— 两个坏文件，而且双方都以为成功了。
  两端发起前都要检查「有没有传输在进行」。
- 文件落盘目录：平板 = `context.getExternalFilesDir(null)`；Windows（Agent）= `%USERPROFILE%\Downloads\ScreenLink\`
  （`FileTransferChannel.ReceiveDirectory`）。
  ⚠️ **这个路径不能由代理自己算** —— 代理是用 **winlogon 的 SYSTEM 令牌**启动的
  （TigerVNC 的做法：注入输入不受 UIPI / 安全桌面限制），
  代理进程里的 `UserProfile` 是 `C:\Windows\System32\config\systemprofile`，
  **不是登录用户的主目录** → 文件落到用户根本找不到的地方，
  而界面进程（跑在登录用户下）算出来的是另一个路径 ——
  两边对不上，「打开接收目录」打开的是空目录。
  **解法**：服务解析出「**有人登录的那个会话**」的用户目录
  （不是代理所在的会话！实测本机控制台会话停在登录界面、**没有登录用户**，
  操作者人在 RDP 会话里），通过 `--receive-dir` 传给代理；
  代理再把实际路径写进健康文件（`ReceiveDirectory`），界面用它显示和打开。

- `Win32.IsSecureDesktop()`：拆成了 `TryIsSecureDesktop(out bool)`，
  **判不出来时一律当安全桌面**（保守）—— 判错成"不是"正是那次 40 分钟断链的触发条件
- `ThreadedCapture` 的采集区域 **Y 坐标**以前被静默丢弃（已修：BitBlt/DXGI/FindMonitorDC 全用真 Y）
- `ICodecAPI`：**别手搓 vtable 下标**。slot 3/4 是 `IsSupported`/`IsModifiable`，
  `GetValue` 是 slot 8、`SetValue` 是 slot 9；值参数是 **VARIANT\***（16 字节，vt 在偏移 0、
  值在偏移 8，VT_UI4=19）。以前写错了 → 硬件编码器参数**从来没设进去**却一直报"成功"
- `MFT_FRIENDLY_NAME_Attribute = 314ffbae-5b41-4c95-9c19-4e7d586face3`
  （以前用的 `5d34d0d0-…` 在 SDK 里根本不存在 → 编码器名字永远为空）
- 硬件 MFT 要求**先设输入类型**才能枚举输出类型（`MF_E_TRANSFORM_TYPE_NOT_SET = 0xC00D6D60`；
  注意 `0xC00D6D77` 是 `MF_E_TRANSFORM_ASYNC_LOCKED`，别认错）
- Intel QSV 在这台机器上**不可用**：所有调用返回 `0xC00D6D77`（驱动初始化不了设备，
  重启无效）→ 退回微软软件编码器 `H264 Encoder MFT`。UI 会显示 `（软件）` 并给橙色警告
- `InputKind.Scroll(4)` 的 `y` 字段 = **滚轮格数**（不是"屏/秒"）→ 见上面第 ⑦ 条第 ⑤ 点
- 触摸校准偏移存在 prefs：`calib_x` / `calib_y`（**归一化坐标**，0.01 = 视频宽度的 1%，
  ±5%），设置面板里两个 SeekBar → `normalizeToContent` 里叠加
- Windows 侧的触摸/键盘诊断日志：
  - 「触摸回传: Down 归一化(x,y) → 桌面(x,y)，区域 …」→ **Down 每次都记**，
    Move 才按 20 条节流（以前一律节流 → 用户点一下日志里啥都没有，根本没法排查）
  - 「注入校验: 请求(x,y) 实际(x,y) 偏差(dx,dy)」→ 注入后立刻 `GetCursorPos` 对比
  - 「滚轮: N 格（累计零头 X 格）」

## 广播（多平板）

设置 →「连接方式」→ 勾选「广播到局域网里的所有平板」。**默认关。**

### 语义（和产品一起定的）

* **所有平板显示同一个画面** —— 同一个显示器、同一个 Windows 会话。
  触摸/按键都注入同一个桌面（多块副屏的用法）。
* 主平板保留全部功能（会话切换、显示器选择、文件传输目标）；
  副屏平板只当「镜像副屏」。
* 只在 **WiFi** 模式有意义（USB 一根线只能接一台平板）。
  界面在 USB 模式下会把开关藏起来并强制取消勾选。

### 为什么可行（关键：编码一次，发 N 次）

采集和编码只有一份（`ScreenCapture` + `H264Encoder`），
所以 **CPU 不会乘以台数** —— 每帧只是多几次 socket 写。
带宽是 N × 码率（6 Mbps × 5 台 = 30 Mbps，WiFi 吃得消）。

### 实现要点

| 位置 | 做什么 |
|---|---|
| `LanDiscovery.DiscoverAllAsync` | 原来 `DiscoverAsync` **第一个应答就返回**；新增的收齐窗口期内所有应答（按地址去重）。Android 端的应答逻辑是「谁问回谁」，所以一次广播探测就能找出全场 —— **平板端不用改** |
| `LinkSessionRunner._peers` | 副屏列表（`TabletPeer`）。主链路 `_link` 完全不动 |
| `PeerSuperviseAsync` | 独立的监督循环：每 3 秒发现一次，把没连上的接进来。**与主链路完全独立** —— 副屏连不上 / 变慢都不影响主平板 |
| `BroadcastFrameToPeers` | 扇出发帧。**不能 await** —— 慢的副屏会自己丢帧（`TabletPeer.Sending` 标志），绝不能拖慢主平板 |
| `SyncToPeersAsync` | 会话列表 / 显示器列表 / 状态 / 流参数同步给副屏（决定由主平板做，结果同步过去） |

### 坑

- ⚠️ **判断"是不是 WiFi"要看 `ActiveTransport`（实际链路），不能看配置里的 `LinkMode`**。
  配置是 `auto` 时实际可能走 USB 也可能走 WiFi —— 按配置判断的话，
  「auto + 没插线」这种最常见的组合就没法广播了。
- ⚠️ **主平板的地址必须记下来**（`PrimaryAddress`），否则广播会把同一台平板
  再连一次（平板只接受一条连接，第二条会被拒）。
  两条路径都要记：主动拨号（WiFi 发现）和**平板主动连进来**（取 socket 的对端 IP）。
- ⚠️ **文件传输必须按目标路由**：
  * PC → 某台平板：`SendRequest.Target`（空 = 主平板，`all` = 全部，副屏 id = 地址）；
  * 平板 → PC：**回 Ack 必须回给它自己那条链路**（`FileTransferReceived` 带 `sourceId`）——
    回给主平板的话，发起方永远收不到确认，会一直挂到 120 秒超时。
- ⚠️ 副屏连上后要补发 **流参数 / 编码参数**（`ConnectPeerAsync` 里做），
  否则它的解码器不知道分辨率，会一直等。
- ⚠️ 广播开关的**配置会被设置窗口写回** —— 改完配置别开着设置窗口就重启服务
  （它会把内存里的旧值再写一遍）。测试时先关掉界面。

### 自测

`MfTest.exe faketablet [udpPort] [tcpPort] [秒数]` —— **假平板**：
UDP 应答发现探测包（和 Android 端一样）+ TCP 接收视频帧和文件。
真机只有一台平板时，用它验证"多台平板同时在放画面"。

实测（2026-12-09，1 台真机 + 1 台假平板）：
假平板收到 1020 帧视频；指定发给它 3 MB 文件 → 精确送达；
`Target=all` → 真平板确认保存、假平板收到 1048576 字节。

## 七、通用化（当前最高优先级）

见 `docs/GENERALIZATION-PLAN.md`。要点：

- 分层：核心功能（无驱动、任何机器可用） + 可选增强（虚拟 HID）
- P0：`android/local.properties` 去机器依赖、RID 参数化（x64+arm64）、
  真正的安装器（MSI/EXE）、驱动 attestation 签名
- ~~P1：Windows 端「某块显示器」下拉要列**代理会话**的显示器（现在列错了，选了不生效）~~
  ✅ 2026-12-10 已修：Windows 界面改为读 `agent-health.txt` 的 `Displays`
  （由代理枚举），并新增「扫描」按钮 + `RequestDisplayList`(0x26) 协议，
  平板端同样是「扫描 + 勾选列表」。

### 7.1 平板多实例（一台平板同时投 4 台 Windows）

方案见 `docs/MULTI-INSTANCE-PLAN.md`。**M1/M2/M3 已完成**（2026-12-11 提交
`1132dbc` / `a658d2d` / `c9bc889`）。几条最容易搞错的结论：

- **Windows 端一行都不用改**。`AcceptIncoming` 默认 `true`，`EnsureListener()` 在
  `IPAddress.Any` 上监听，WiFi 模式下每轮都会先挂监听 —— 平板主动拨号连进来这条路
  本来就是常态。所以"多台 Windows 各自独立"这件事，Windows 侧没有工作量。
- **不要搞端口池**（5000/5010/5020/5030）。平板是**拨号方**，端口由被连的 Windows 决定；
  平板自己监听哪个端口在"平板连别人"的场景里根本用不上。真正的改动只有一件事：
  把 `ScreenLinkService` 里那些**服务级状态字段**搬进一个 `TabletSession` 对象，
  让 `sessions` 能装多个。
- 现有「广播」是 **1 台 Windows → N 台平板**（同一画面）；本需求是
  **1 台平板 → N 台 Windows**（不同画面）—— 拓扑相反，别混。
- 实测底数（平板 30481af8）：`c2.qti.avc.decoder.low_latency` 并发上限 **16**、
  内存 7.6 GB、8 核 → 4 路硬解没问题；瓶颈是 **WiFi 带宽**（4×6 Mbps = 24 Mbps），
  所以推荐「四宫格缩略 5fps + 点开放大全速」。

#### 四宫格的三个硬约束（2026-12-11 实测踩出来的）

1. **格子位置永远不动**。SurfaceView 在 View 树里移动会**重建 Surface**
   （surfaceDestroyed → surfaceCreated），画面会黑一下。所以固定建 4 个格子，
   连了几台就显示几格（没连的那几格**缩成 1px**，不是 GONE —— 见下），
   切换单画面/四宫格时改的是"哪个解码器绑到哪块 Surface"，**不是**搬 SurfaceView。
2. **每路一块 Surface、一个解码器**。共用一块会让两台电脑的画面互相覆盖（乱闪）。
   `MediaCodec` 也不能同时输出到两个 Surface。
3. **每格独立触摸**。在 A 那格点一下必须打到 A，不能打到"当前焦点那一路"——
   看着 A 的画面却操控了 B，这种错位最难察觉。
   服务侧对应 `sendInputTo(sessionId, ...)`，不能复用 `sendInput()`（那个走焦点）。

#### 四个必须判 `isValid` 的地方（都是"SurfaceView 隐藏后仍返回那个对象"）

`holder.surface` 在 SurfaceView 被隐藏/销毁后**仍返回原对象**，但原生 Surface 已释放：
- `MediaCodec.setOutputSurface()` → `IllegalArgumentException: The surface has been released`
- `H264Decoder.Cmd.SetSurface` → 必须判 `isValid`，无效就 `releaseCodec()`
- 服务侧 `bindGridSurfaces` / `attachDecoderSurface` → 无效的 Surface 不绑

#### 解码器跟着 Surface 走，不跟着连接走

没有 Surface 的链路**不要建解码器**：建了每收到一帧就白跑一次解码，
而且 `Cmd.SetConfig` 会因为"分辨率从 0 变成 1920"反复"重建解码器"——
日志每秒刷几百条、画面全黑。实测踩过。

#### 放大单路 + 顶栏 ▦ 切四宫格（2026-12-11）

产品语义：**每个格子都能单独放大**（⛶），顶栏还有个 ▦ 一键在 4 屏 / 单屏之间切。

- **⛶ 在每格标题条右侧**。点画面 = "操作这台电脑"，点 ⛶ = "看这台电脑"，
  所以 ⛶ 要 `focusSessionId = 该路` + `gridMode = false` + `gridModeUserSet = true`。
  ⚠️ 最后那个标志**必须置 true**：否则 `applyDisplayMode` 按"≥2 路自动四宫格"
  又切回四宫格 → 点了 ⛶ 像什么都没发生。
- **▦ 只有 ≥2 路时可点**（1 路时置灰），切到单画面时**清掉 `focusSessionId`**
  （那是 ⛶ 的锁定；用户按 ▦ 应该跟焦点走，不该还锁着上次放大的那一路）。
- ⚠️ **单画面时格子缩成 1px，绝不能 GONE/INVISIBLE**：
  SurfaceView 一旦不可见，Surface 立刻销毁 → 正在解码的那几路当场报
  `rendering to non-initialized(obsolete) surface`，画面全黑，切回来还要等一个 IDR。
  缩成 1px 时 View 仍是 VISIBLE、Surface 活着、解码器继续跑 → **切换是瞬时的**。
  实测 ▦ 来回切、⛶ 进出都没有黑帧。
- **`singleModeSessionId` 记"大图现在画的是哪一路"**，大画面的触摸按它路由
  （`sendInputTo(singleModeSessionId, …)`）。不能按"当前焦点"路由 ——
  看着 A 的画面却操控了 B 是最难察觉的错位。实测单画面点一下只有放大那台收到 Input。
- **大图那一路断开要能自动退回**：`applyDisplayMode` 重算 `bigId`
  （锁定的那路没了 → 跟焦点 → 再不行取第一路）。实测杀掉放大中的假 A，画面换成另一路。
- 布局按连接数走 `applyGridLayout`：1 路满屏 / 2 路左右各半 / 3 路上排两格 + 下排整格 /
  4 路 2×2（≥3 路留 6dp 缝）。**只改 `layoutParams`**（宽高 + 边距 + gravity）。
  途中断开一路会立刻重排（实测 4 路 → 杀掉一路 → 自动变 3 路布局）。
- ⚠️ 同一路**不能**既绑格子又绑大图（一个 MediaCodec 只能输出一块 Surface）。
  对照表里允许同时出现，由服务按"大图是否 isValid"做优先级兜底 —— 那是为了
  切单画面那一瞬间 `videoView.holder.surface` 还没建好时不至于两头都空。

#### 平板端「连接」抽屉 + 连接历史

- 顶栏最左 ☰ 按钮 → 左侧滑出 340dp 抽屉（当前连接 / 连过的电脑 / 添加电脑 / 清空历史）。
- 连接历史存**独立 prefs 文件** `screenlink_history`（不跟服务的 `screenlink` 混，
  免得服务重启时把历史覆盖掉）。
- **只记平板主动拨出去、且握手成功的地址**——连不上的不记，
  否则用户下次点了又连不上，反而以为程序坏了。
- 编解码是**纯 Kotlin**（`HistoryCodec`，制表符分隔 + 转义），
  不引第三方库也不碰 `org.json`（那个在 JVM 单测里是抛异常的桩）→ 能直接单测。

#### 验证多路时怎么造第二台电脑

`tools/fake-windows.py` 有两种模式：
- **客户端模式**（默认）：假 Windows **拨进**平板（要 `adb forward tcp:6001 tcp:5000`）
- **服务端模式**（`--listen`）：假 Windows **监听**，等平板拨进去
  （要 `adb reverse tcp:6101 tcp:6101`）—— 用来验证"平板端接入"那条路

⚠️ Windows 端服务跑着时会把 `adb forward` 全清掉并抢走 5000 端口，
造多路假 Windows 前要先 `Stop-Service ScreenLink`。

## 八、多语言（中英双语）

两端都支持 **中文 / English**，默认**跟随系统语言**；界面里可以手动选，选择会被记住。

### Windows 端

设施全在 `windows/ScreenLink.Windows/Localization/`：

| 文件 | 作用 |
|---|---|
| `Loc.cs` | 核心。`Loc.Get("Key")`、`Loc.Get("Key", arg0)`；内部是 `INotifyPropertyChanged` + **索引器**，切换语言时所有绑定自动刷新 |
| `LocExtension.cs` | XAML 标记扩展：`Text="{loc:Loc Key=About_Title}"`（根元素要声明 `xmlns:loc="clr-namespace:ScreenLink.Windows.Localization"`） |
| `UiSettings.cs` | 语言偏好存 `%LOCALAPPDATA%\ScreenLink\ui.json`（**故意不写服务的 `screenlink.json`** —— 那是服务在管，两边抢同一份文件会互相丢字段） |
| `Strings.<区域>.zhCN.json` / `.enUS.json` | 文案本体，**嵌入程序集**（改了要重编）。按区域拆文件，各块界面各改各的，`Loc` 会把同语言的所有文件合并 |

**⚠️ 语言段必须写成 `zhCN` / `enUS`，不能写 `zh-CN` / `en-US`！**
实测踩了很久：SDK 的 `AssignCulture` 会把文件名里能被 `CultureInfo` 解析的段当成「带区域性的资源」
→ 走卫星程序集那条路 → **主程序集里根本没有这些 json**。症状极具迷惑性：
`dotnet msbuild -getItem:EmbeddedResource` 看得到项、`GetManifestResourceNames()` 查不到。
`zhCN` 解析不出区域性就正常了。csproj 里还显式给了 `ManifestResourceName`，不依赖 SDK 的命名推断。

其它约定：

- **Key 只能用字母数字下划线**，不能有 `.` `[` `]` —— 索引器绑定路径会解析失败。命名用 `区域_用途`（`Main_Status_Running`）。
- 缺 key 时：先退回中文 → 再退回 key 本身，并在 Debug 输出里报一次（漏翻译一眼能看出来）。
- **动态列表不刷新**：下拉框项、页签按钮这些不是绑定，切换语言不会自动变 → 订阅 `Loc.LanguageChanged`，
  在回调里用 `Dispatcher.Invoke` 重建并保持选中项。
- **翻译后的字符串绝不能拿来做逻辑判断**（哨兵值、菜单项匹配）—— 改成字段引用 / `Tag` / 下标。
- 坑：`Loc` 里曾经有个 `public const string System` 把 `System.*` 命名空间遮住了（编译直接报错）
  → 已改名 `FollowSystem`；`UseWindowsForms=true` 让裸写 `Binding` 二义 → 用 `global::System.Windows.Data.Binding`。
- 语言下拉在主窗口顶栏（`LanguageCombo`）：跟随系统 / 中文 / English。

### Android 端

- `res/values/strings.xml`（**默认 = 中文**）+ `res/values-en/strings.xml`；
  平板图标名有 `values-sw600dp/` 和 `values-en-sw600dp/` 两份 `app_name`。
- 应用内切换走 prefs + `attachBaseContext`/`createConfigurationContext`（`MainActivity` 是
  `android.app.Activity`，**没有 androidx**，用不了 `AppCompatDelegate.setApplicationLocales`）。
- Manifest 的 `configChanges` **不含 `locale`** → 系统语言变化会重建 Activity；
  `onDestroy` 里 `if (!isChangingConfigurations) stopService(...)` 保证重建时不停服务。
- ⚠️ `protocol/Protocol.kt` 里的 `display()` 是 **UI 文案却放在 protocol 包**，而且被
  `DisplayListTest.kt` 断言了中文字符串 —— 改它必须同步改测试。
- ✅ 通知渠道名/描述：`createNotificationChannel` 对**已存在**的渠道**会**更新（实测：中文下建的渠道，
  切到 English 后 `mName` 变成 `Casting service`，切回中文又变回 `投屏服务`）；只有用户手动改过的项
  （重要程度、声音…）才锁住。**别再照抄"不会更新"那句旧结论**。
- ⚠️ `LocaleHelper.wrap()` 在「跟随系统」时**不能**原样返回传入的 context：服务的 base context 在创建时
  就按当时的偏好固定了语言（服务不随切换重建），从 English 切回「跟随系统」会拿回旧英文。
  → 现在按 `LocaleList.getDefault()` 重建（实测：切回后底部状态消息和通知都回到中文）。
- ⚠️ 状态消息（底部第二行）是**服务**用 `str()` 生成的，切语言时要在 `refreshNotification()` 里顺带
  `publishState(phase = currentPhase())` 重发一次，否则界面要等下一次状态更新（监听状态下可能很久）；
  显式传进来的消息（错误详情）不重发，免得丢详情（`lastMessageExplicit`）。
- ⚠️ **Windows Core 写死的「整个桌面」**（`CaptureTarget.VirtualScreen().Title`）会通过协议发到平板，
  英文界面下露出中文 → 平板端 `localizedSourceTitle()` 映射到 `R.string.display_whole_desktop`
  （和 Windows 端「序列号」是同一类问题：Core 没有多语言，界面层自己拼）。

### 英文比中文长：会撑破的地方（实测）

中文 2~4 个字能说完的，英文要 8~15 个字母。固定尺寸的界面在英文下会出问题，**改完一定要切英文截图看**：

| 位置 | 症状 | 修法 |
|---|---|---|
| 主窗口顶栏 | 状态胶囊被裁得只剩一个绿点 | 英文胶囊/副标题/主按钮文案缩短；`StatusPillText` 和副标题加 `TextTrimming="CharacterEllipsis"` 兜底 |
| 右列「运行状态」 | 名和值连成一片（`ConnectionService running`） | `StatusKey` 样式加 `Margin="0,0,8,0"`；右列 320 → 340 |
| 「关于」窗口（960×540 固定） | 英文右列超出 11px → 冒出滚动条 | 缩短英文文案（须知 / 微信说明各压到 2 行 / 1 行），不要动布局 |
| 帮助窗口导航列 | `Quality & performance` 被裁 | 导航列 176 → 200 |
| 平板设置面板（760dp 两列） | 英文换行多 → 左列被撑高，`Language` 行被挤出屏幕 | 面板本身是 `ScrollView`（`settingsPanel`），能滚到底；实测滚到底能看到 `Language  English ▾` |

其它两个坑：

- **`RoutedUICommand.Text` 不是 DependencyProperty** —— 写 `Text="{loc:Loc Key=...}"` **编译能过、启动即 `XamlParseException`**。
  只能手工刷（`ApplyCommandTexts()`，建窗口和切语言各一次）。`Button.Content` / `ToolTip` / `TextBlock.Text` /
  `Window.Title` 都是真 DP，可以放心用绑定。
- **Core 里写死的中文会在英文界面露出来**（如 `AdbDeviceInfo.Detail` 里的「序列号」）。
  Core 是服务 / 代理 / 界面共用的、没有多语言 → 界面层自己拼（`BuildDeviceDetail()` + `Main_Device_Serial` key）。

验证手段：`verify-i18n.ps1`（中英各截主窗口/关于/帮助，并扫界面上残留的 `Area_Key` 原文 = 漏翻译）、
`dump-about.ps1`（量每个元素的坐标，算出溢出多少像素）。

### 怎么验证（实测过的方法）

```powershell
# 1) 预置语言再启动（验证读取 + 绑定）
$p = Join-Path $env:LOCALAPPDATA 'ScreenLink\ui.json'
[System.IO.File]::WriteAllText($p, "{`n  `"language`": `"en-US`"`n}`n", (New-Object System.Text.UTF8Encoding($false)))

# 2) 运行时切换（验证绑定自动刷新 + 持久化）：UIA 展开 LanguageCombo，选中第 3 项
```

现成脚本在 `%LOCALAPPDATA%\Temp\opencode\`：`shot-main.ps1`（启动+截图+读下拉框）、
`switch-lang.ps1`（默认 → 运行时切英文）、`dump-about.ps1`（量每个元素的坐标，用来查溢出）。
⚠️ 这些脚本**故意写成纯 ASCII** —— PowerShell 5.1 读无 BOM 的中文会按 ANSI 解码，脚本直接解析坏。

改完文案记得跑 `tools\build-up.ps1`（嵌入资源要重编，`UP\Windows` 才会更新）。

### 安卓真机验证（2026-12-07 实测，平板 30481af8 / HyperOS V816 / Android 16）

**装包**：`adb install` 和 `pm install` 都会走 MIUI 的 `verifyInstallFromShell` → 弹
`com.miui.permcenter.install.AdbInstallActivity`。它一旦自己判拒绝，**25 毫秒**就 `finish`
（logcat 里 `START … AdbInstallActivity` → `deliverResultForFinishActivity`），报
`INSTALL_FAILED_USER_RESTRICTED: Install canceled by user` —— 屏幕上**看不到任何弹窗**，
极易误判成"签名不对"。排查顺序：

1. `adb logcat -c` → 装包 → `adb logcat -d -v threadtime | grep -i AdbInstall` 看对话框活了多久；
2. 设备必须**已解锁 + 屏幕亮着**（`dumpsys power | grep mWakefulness`、`dumpsys window | grep isKeyguardShowing`）；
   熄屏/锁屏时 MIUI 直接判拒绝。`adb shell input keyevent 224` + `input swipe 1524 1950 1524 300 300` 能解锁（无密码时）；
3. 开发者选项里的「**USB安装**」「**USB调试（安全设置）**」状态（`am start -a android.settings.APPLICATION_DEVELOPMENT_SETTINGS` 后 dump）；
4. **别**用 `am start -a android.intent.action.VIEW -d file:///…apk` 装包 —— MIUI 会把你导到开发者选项页。

**驱动界面**：

- 投屏中 `uiautomator dump` 会 `ERROR: could not get idle state.`（画面一直在刷）→ 改用
  **截图 + 裁剪量坐标**（`crop.ps1`，`System.Drawing`）。屏幕 3048×2032、400dpi → **1dp = 2.5px**，
  面板 760dp = **1900px**（x ≈ 574…2474）。
- 下拉弹窗的位置规律：贴着 Spinner 上方，**最后一项在 Spinner 上方约 85px、项间距约 120px**。
- 面板是 `ScrollView`：滑动时用**右列**（x≈2000，没有下拉框）最安全；起点落在左列的 Spinner 上会
  直接被当成"选了下拉项"，把语言改了（踩过）。
- release 包**不能 `run-as`** → 读不到 prefs，只能靠 UI + logcat（`切换界面语言: xx`）判断。
- 切语言后解码器会重建 → 画面黑一下、fps 掉到 0（等关键帧），几秒内恢复；**服务不会重启**
  （`dumpsys activity services com.screenlink.android` 的 `ServiceRecord` / `createTime` 不变）。
- 全新安装会弹系统通知权限框（系统语言，**不**随应用内语言变）。

---

## 九、2026-12-24 这一轮：副屏"黑屏被误判" + 托盘右键两项

> 实测机器是 **AMD Radeon 780M + RTX 4060 笔记本（2880×1800）**，不是第四节写的 Intel N150 小主机；
> 副屏是虚拟显示器 **MttVDD**（`\\.\DISPLAY10`，1920×1080 @ 2880,0）。

### 1. 副屏"黑屏"被当成 RDP 抓不到画面 → 平板上的副屏凭空消失（已修）

**现象**：物理屏熄屏再亮起来之后，副屏在 Windows 里**还在**（attached、拓扑仍是 Extend），
但内容变成**黑底 + 一条任务栏**（壁纸没重绘）。代理把它当成"远程桌面会话里屏幕 DC 是空的"，
把采集目标换成前台窗口 → `StreamConfig.displayIndex` 变成 -1 → 平板把副屏勾选"纠正"回整个桌面
→ 用户看到的就是"副屏消失了"，而且**再也回不来**（窗口一直能抓到，兜底没有回头路）。
实测两次（15:33:38 / 15:46:13），日志里是「屏幕采集返回全黑…自动改为抓取前台窗口」。

**怎么确认"副屏还在但全黑"**（别靠猜）：在控制台会话里枚举显示器 + 量亮度
（`EnumDisplayDevices` + GDI BitBlt 取样）。实测重设拓扑（`SDC_TOPOLOGY_EXTEND|APPLY`）、
INTERNAL↔EXTEND 来回切、`ChangeDisplaySettingsEx` 重设当前模式**都返回成功但画面不变**
—— 问题不在拓扑，在"黑屏被误判 + 没有回头路"。

**修法**（`LinkSessionRunner` / `ScreenCapture`）：

- 采集目标是**明确选中的显示器 / 区域**、且代理跑在**控制台会话**里时，全黑是**合法内容**，
  不再触发"改抓窗口"（RDP 会话保留原兜底 —— 那里屏幕 DC 本身可能就是空的）。
- 窗口兜底加了**回头路**：每 5 秒用一次性 GDI 取样（`ScreenCapture.ProbeRegionLuma`，
  **不碰采集流水线**，复用实例会把 DXGI / 多线程流水线重置掉）探测原目标，
  连续两次有画面就切回去。
- 外部换采集目标（配置 / 平板 / 一键扩展副屏）时清掉兜底状态 —— 否则恢复逻辑会把用户刚选的屏换掉。
- 帧判定与区域探测共用同一个阈值常量（`BlankLumaThreshold`）。

**自测**：`MfTest.exe blankprobe`（调生产代码；`--frames` 才做真实采集一帧的帧级核对）。
**验证**：副屏全黑时用 `simulate-blank.flag` 强制走一遍，采集目标始终是 `\\.\DISPLAY10`，不再切窗口。

### 2. 显示布局看门狗（`windows/ScreenLink.Agent/DisplayWatchdog.cs`）

每 3 秒（挂在代理的 1 秒轮询里限速）：

1. 布局签名变了（拓扑 / 序号 / 位置尺寸）→ 重新扫描并把新列表推给平板；
2. 采集目标是"某块显示器"但已**过期**（屏没了 / 序号变了 / 位置尺寸变了）→ 按配置
   （设备名优先、其次序号）重新解析 —— 采集目标里的矩形是选屏那一刻的快照，显示重新枚举后就废了；
3. 配置要投的屏**整个不在了**、而系统里还有虚拟屏 / 未点亮的屏 → 重新切一次扩展（限速 30 秒）。

### 3. 托盘右键两项（不用打开主窗口）

- **「转换为辅助屏幕（USB-C）」** = 主界面「一键切换为扩展副屏」的托盘版：
  确认服务在跑（没跑就顺手启）→ 单屏且没装虚拟显示器驱动时引导装内置驱动（**要弹确认**，装驱动要 UAC）
  → 写 `extend-display.flag` → 3 秒后读健康文件，用**托盘气泡**报结果。
- **「连接到 ▸」**：菜单展开时**异步**枚举（先显示"正在扫描…"，同步枚举会把右键菜单卡死），分三组：
  **已配对 / 连过的**（`%ProgramData%\ScreenLink\paired-tablets.json`）→ **当前 USB 设备**（adb，带名字）
  → **局域网里的平板**（UDP 发现）。点一台就把 `LinkMode` + `WifiHost`/`WifiPort` 或 `AndroidSerial`
  **写进 `screenlink.json`**，再写 `connect-now.flag` 让代理立刻重连
  （代理还会顺手清掉平板端「已手动退出」标记 —— 不清的话主动点连接会毫无反应）。

**新增配置项**：`AndroidSerial`（只连这台 USB 设备；空 = 自动选第一台）。
**「已配对」名单只是住址簿，不是白名单** —— Windows 端以前根本不记平板（密钥只存在平板那边，
按 deviceId 存"已配对的电脑"），连接照样要过协议 v2 的配对认证（USB 隧道除外）。

### 4. 这一轮顺带发现的两个既有问题（**没动**）

- `DxgiCapture.TryCreate` 里 `IDXGIOutput5.DuplicateOutput1` 在**第二个进程**里对虚拟屏调用时
  会抛 `AccessViolationException`，.NET Core 抓不住、**进程直接死**（代理自己那条路目前正常）。
  所以 `MfTest.exe blankprobe` 默认不碰 DXGI（`--frames` 才碰）。
- 仓库里**没有 `tools\platform-tools`** → `tools\build-up.ps1` 产出的绿色版**不含 adb**
  （USB 模式开箱不可用）。现网跑的 `D:\Windows` 是自带 adb 的。

### 5. 清晰度升级：副屏分辨率（2026-12-24 下午）

**"字体不清晰"的真正原因不是码率，是分辨率被拉来拉去**：

平板端日志（`MainActivity`）会直接给出放大系数：

```
upscale: container=3048x2032 rect=3048.0x1905.0 video=2304x1440 windowScale=1.0 → 1.3229166
```

`video=2304x1440`（还是被自适应缩放降到 90% 的结果）被放大 **1.32 倍**铺满平板 → 文字必糊。
**平板上 1:1 原始像素显示**（顶栏「1:1」按钮 / 设置开关）时 `upscale = 1.0`，字才是锐的。

**分辨率阶梯（这台机器实测，虚拟屏 MttVDD）**：

| 副屏分辨率 | 平板放大 | 帧率 | 说明 |
|---|---|---|---|
| 1920×1080 | 1.59× | 30 fps | 糊 |
| 2560×1600 | 1.19× | 22 fps | 折中 |
| **3048×2032（= 平板原生）** | **1.0×** | **24 fps** | **1:1，最清晰** |

⚠️ DXGI 采集成本跟**整块输出**的像素走（`CopyResource` 整张纹理），不是跟裁剪区域走 ——
所以副屏分辨率越高，单帧越贵（1920×1080 → 28 ms，3048×2032 → 40~60 ms）。

**改副屏分辨率的机制**（`VirtualDisplayController`，实测有效）：

1. 驱动宣告的模式**完全来自** `C:\VirtualDisplayDriver\vdd_settings.xml` 的 `<resolutions>` 列表；
2. 目标模式**已在列表里** → 直接 `ChangeDisplaySettingsEx` 切（**不用重启设备**，最快）；
3. 目标模式**不在列表里** → 往 xml 里加一条 → **重启虚拟屏设备节点**
   （`CM_Disable_DevNode` / `CM_Enable_DevNode`，要管理员 → 只有代理能做）→ 再切模式。

⚠️ 重启设备节点有两个坑（都实测撞过）：

* **设备名会变**：`\\.\DISPLAY10` → `\\.\DISPLAY11`。所以认副屏必须认 **DeviceId**（`Root\MttVDD`），
  新增配置项 `DisplayId` 就是干这个的（`CaptureTargetFactory` 先按 DeviceId 找，再按名字 / 序号）；
* **采集会失败几秒** → 代理会以为"采集停滞"而自杀重启（实测连着重启 3 次）。
  新增 `LinkSessionRunner.CaptureStallGraceUntil` 宽限期（改动显示状态前先设 30~60 秒）。

**自适应缩放必须锁住**：用户明确选了分辨率之后，`AdaptiveScaleEnabled=false` ——
否则自适应会为了凑 60fps 把采集分辨率降回去（实测 100% → 90%），清晰度刚提上来又被压回去。
同时把帧率目标从 60 降到 30（高分辨率下这台机器跑不满 60fps，硬凑只会白白折腾）。

**新增配置项**：`SecondaryResolution`（空=不干预 / `auto`=跟随平板 / `2560x1600` 等）、
`DisplayId`（副屏的稳定标识）。界面「副屏卡片」里新增了「副屏分辨率」下拉框。

**「跟随平板」的时序坑**：写 flag 的那一刻平板可能还没连上 → 拿不到它的原生分辨率 →
这次请求白发了。所以代理还有一个「平板连上后自动补上」的同步（限速 30 秒）。

### 6. ⚠️⚠️ DXGI 的雷：虚拟屏上 `DuplicateOutput1` 会**原生崩溃**

**症状**：代理被服务反复重启（每 5~8 秒一次），退出码 `0xC0000005`，
事件日志里是：

```
System.AccessViolationException: Attempted to read or write protected memory.
   at Vortice.DXGI.IDXGIOutput5.DuplicateOutput1_(...)
   at ScreenLink.Windows.Core.Capture.DxgiCapture.TryCreate(...)
```

`.NET Core` **抓不住**原生 AV → 进程直接死，try/catch 完全没用。

**触发条件**：在 IddCx 虚拟显示器上新建 DXGI 复制（副屏换过分辨率 / 设备节点重启过之后必现；
1920×1080 上跑几小时都没事）。

**修法**：`DxgiCapture` 里先判断这个 DXGI 输出是不是**虚拟显示器**
（`Description.DeviceName` 对上 `ScreenCapture.ListDisplays()`，再看 DeviceId 是不是 `Root\…`），
是的话**跳过 `DuplicateOutput1`**，改用旧版 `IDXGIOutput1::DuplicateOutput`；
旧版也不行就跳过这个输出 → 上层退回 GDI BitBlt（慢一点，但绝不崩）。

⚠️ 这条**不是**我引入的（改动前就存在），但它会把"改分辨率"这个功能变成"代理崩溃循环"，
所以改分辨率的功能必须先排掉这颗雷。

### 7. 这一轮顺手修掉的两个 bug

- 副屏分辨率的 flag 处理读的是**代理启动时的配置快照** → 界面刚改的配置它看不见
  （日志：「配置是「不干预」」）。现在改成**现读磁盘上的配置**。
- 显示看门狗重建采集目标后**没更新配置里的副屏标识** → 设备名变了就再也认不出那块屏。
  现在会顺手把 `DisplayIndex` / `DisplayName` / `DisplayId` 一起更新。

### 8. 最终方案：**1920×1080 源 + 平板自动 1:1**（清晰 + 流畅 兼得）

**关键认知**：副屏是 1920×1080 并不等于糊 —— 糊的是"**被放大**"。
把源分辨率提到 3048×2032 确实能 1:1，但 DXGI 采集成本是**整块输出**的像素
（`CopyResource` 整张纹理），帧率会掉到 20~25。

真正该做的是：**源保持 1920×1080（采集便宜 → 40 fps），平板按 1:1 原始像素显示**
（每个源像素落到一个屏幕像素 → 字是锐的，画面只是没有铺满，四周留黑边）。

**平板端改动**（`VideoGeometry.shouldUseNativeScale` + `MainActivity`）：

* 显示模式改成**三态**：`自动` / 强制 1:1 / 强制铺满（prefs 存 Int）。
* **自动**的判据 = "会不会被放大"：源比屏幕小 → 用 1:1；源比屏幕大 → 铺满（等比缩小，等价）。
* 老的 Boolean 偏好要迁移：`prefs.getInt` 碰到 Boolean 会抛 ClassCastException，
  所以先看 `prefs.all[]` 的实际类型（老值 false → 归到「自动」）。
* 实际状态会随视频分辨率变 → 设置开关和顶栏按钮都要跟着刷新（`applyNativeScaleUi`）。
* 单元测试：`VideoGeometryTest`（4 个新用例）。

**Windows 端**：`SecondaryResolution` 默认改成 **1920x1080**（不是 auto）；
副屏分辨率变了以后要"保持一致"（`TrySyncSecondaryResolutionAsync`，限速 30 秒）——
改分辨率可能要重启虚拟屏设备节点，重启后驱动可能回到自己的默认分辨率。

**最终实测（这台机器）**：

| 项 | 值 |
|---|---|
| 副屏（虚拟显示器） | 1920×1080 |
| 推流 | 1920×1072 @ **39~43 fps** |
| 平板放大系数 | **1.0**（1:1 原始像素） |
| 1:1 裁剪看字 | 锐（笔画边缘是硬的） |

⚠️ 装 APK 的坑：平板上装的是 **release 签名**，debug APK 装不上
（`INSTALL_FAILED_UPDATE_INCOMPATIBLE`）。**绝对不能卸载**（会丢平板上的配对记录），
只能用 `D:\packageAPK\package-apk.ps1 -BuildType release -Install`。

### 9. 收尾：虚拟屏**彻底不走 DXGI**（GDI 反而更快）+ 1:1 按钮改成三态循环

**为什么虚拟屏不能走 DXGI**：在 IddCx 输出上新建桌面复制会**原生崩溃**
（`0xC0000005`，.NET Core 抓不住 → 代理进程直接死、服务每 5 秒重启一次）。
实测**与用哪个 API 无关**（`DuplicateOutput1` 和旧版 `DuplicateOutput` 都崩），
与**模式**有关：非默认模式（3048×2032 等）必崩。

**现在的做法**：`DxgiCapture.TryCreate` 里**整个跳过虚拟显示器输出**
（`Description.DeviceName` 对上 `ScreenCapture.ListDisplays()`，DeviceId 是 `Root\…` 就是虚拟屏）
→ 上层自动退回 **GDI BitBlt**。

⚠️ 实测结果出乎意料：**GDI 反而更快**。

| 采集路径 | 1920×1072 | 备注 |
|---|---|---|
| DXGI（虚拟屏） | 40~42 fps | 而且随时可能原生崩溃 |
| **GDI BitBlt（虚拟屏）** | **60 fps** | 两线程并行 BitBlt，取帧 27~30 ms，转换 4 ms |

（DXGI 路径只留给物理显示器 —— 主屏/HDMI 屏上它一直没问题。）

**1:1 按钮改成三态循环**：自动 → 强制 1:1 → 强制铺满 → 自动。

⚠️ 顺序很关键：「自动 → 强制 1:1」这一步画面**不变**（自动模式下本来就是 1:1），
所以**手滑点一下不会把清晰度关掉**。之前是"直接取反"，在自动模式下第一次点就切到铺满 —— 反而更糊。

**最终状态（这台机器）**：副屏 1920×1080 → 推流 1920×1072 @ **60 fps** → 平板 `upscale = 1.0`（1:1）。

**用 adb 点平板上的按钮**（这个会话里合成鼠标在 Windows 上无效，但平板可以）：

```powershell
adb shell uiautomator dump /sdcard/ui.xml   # 拿按钮 bounds（1:1 在 1487,22..1707,107）
adb shell input tap 1597 64                  # 点「1:1」
adb logcat -d | Select-String 'upscale:'     # 确认 → 1.0
```

⚠️ 装 APK 必须是 **release**（平板上是 release 签名，debug 包签名不匹配会装不上，
而且**绝对不能卸载** —— 会丢平板上的配对记录）。

### 10. 副屏分辨率 = 电脑主屏分辨率（2026-12-24 晚，最终形态）

用户要的是"副屏跟电脑现在一样分辨率，平板上放大一点就行"。最终状态：

| 项 | 值 |
|---|---|
| 副屏（Virtual Display Driver） | **2880×1800**（= 电脑主屏） |
| 推流 | **2880×1792 @ 27 fps**（满分辨率，码率 28 Mbps） |
| 平板放大系数 | **0.946**（视频 2880×1792 被略微缩到面板可用区 —— 完全不放大） |

#### 改虚拟屏分辨率的完整机制

1. 驱动宣告的模式**完全来自** `C:\VirtualDisplayDriver\vdd_settings.xml` 的 `<resolutions>`；
2. 目标模式**已在列表里** → `ChangeDisplaySettingsEx` 直接切（不需要重启，快）；
3. **不在列表里** → 往 xml 插一条 → **重启虚拟屏设备节点** → 再切。

⚠️ 重启设备节点只能用 **`pnputil /restart-device "<实例id>"`**：
`CM_Disable_DevNode` 对这种**软件设备节点**无效（返回 CR_NO_SUCH_DEVNODE=5，提权也不行），
`devcfg.dll` 的 `DiDisableDevice` 在这台机器上不存在，`SetupDiDisableDevice` 也没导出。
设备节点实例 id 用 SetupAPI 枚举**显示类**（GUID `{4d36e968-…}`）拿，
按 **FriendlyName 含 "Virtual Display"** 匹配 → `ROOT\DISPLAY\0000`。

⚠️ **每次重启设备节点，设备名都会变**（DISPLAY10 → 11 → … → 49），
而且会**留下多个僵尸显示节点**（DeviceId 全是 `Root\MttVDD`，DeviceString 却是各路适配器的名字）。
⇒ 认副屏必须用 `DisplayTopologyManager.PickVirtualDisplay`：
**先认名字里带 "Virtual Display" 的那块 → 再按 DeviceId → 只保留已接桌面的 → 取面积最大的**。
认错的后果很具体：拿到旧的 1920×1080 节点 → "当前分辨率 ≠ 配置" → 无限重启设备。

⚠️ 驱动重启后要 **2~5 秒**才重新宣告模式，而且**每次重启后设备名又变了**
→ 等模式时必须**每轮重新找一次那块屏**（用旧名字查永远查不到）。
另外：**重启后驱动自己就以设置文件的第一项起来了** → 先看当前模式是不是已经是目标，
是就算成功（不用再"切"，切会失败）。

#### 两个"会自己跟自己打架"的坑

* **自适应缩放**：选了分辨率就必须**锁住**它（`AdaptiveScaleEnabled=false`），
  否则它为了凑帧率会把分辨率降回去（实测 2880×1800 被压到 2304×1440 = 80%）。
  ⚠️ 锁要由**配置**驱动（`SecondaryResolution` 非空就锁），不是"执行切换时才锁" ——
  分辨率本来就对得上时不会触发切换，锁就漏了。
* **"保持一致"的同步**：改完分辨率后设备还在抖（实例换名、模式列表慢慢补齐），
  这时"当前分辨率 ≠ 配置"是**正常现象** → 必须有 **120 秒冷却**，否则每 23 秒重启一次设备。

#### ⚠️⚠️ 写配置文件时 JSON 转义会**让服务起不来**

往 `screenlink.json` 写 `"DisplayId": "Root\MttVDD"`（**单个反斜杠**）→ JSON 非法 →
服务的 `AddJsonFile` 在 **Build() 阶段**就抛 → 服务**启动超时**（事件日志 7000/7009
"The service did not respond to the start or control request in a timely fashion"），
**完全看不出是配置坏了**（服务自己的日志一行都没有）。

⇒ 写完配置**必须校验 JSON**（`ConvertFrom-Json`）再落盘；
JSON 里的反斜杠要写两个：`"Root\\MttVDD"`。

#### 机器上同时插着平板和**安卓模拟器**时

adb 列表第一个可能是模拟器（`emulator-5554`）→ 连上发现没装我们的 App →
**每秒"连上→断开"空转**（日志满屏 PeerClosed）。
⇒ `LinkSessionRunner` 选设备时**跳过序列号以 `emulator-` 开头的**；
服务自己的 session0 采集路径也要认 `AndroidSerial`（以前只有代理认）。

## 十、2026-12-24 晚间：配对流程 + 端口 50000 + 选屏被吃掉

### 1. "一直提示配对这台电脑"的真凶

现场：平板反复弹「配对这台电脑」，**输对了码还是弹**。

查 `C:\ProgramData\ScreenLink\logs\agent-*.log` + 平板 logcat，根因是**两件事**：

1. **局域网里还有一台电脑在拨号**：`DESKTOP-O8JA672`（192.168.31.193，deviceId `ecf0b04d…`）
   每 9 秒拨一次平板、一直没配对 → 平板不停弹框。
   用户输的码被绑到**那台**电脑的 deviceId 上 → MAC 对不上 → 「配对码不对」→ 继续弹。
   ⇒ **弹框要的是"发起拨号那台电脑"的码**，不是本机的。
2. **本机的两个真 bug**（已修）：
   - 电脑收到平板的 `AuthFail` 只记日志，**不结束等 HelloAck 的等待** →
     白等 5 秒、报成"可能版本不匹配"，还会**给平板回一条 AuthFail**，
     那条可能落到**下一条连接**上 → 把刚连上的掐掉 → 平板再弹一次框。
   - 平板的 `AuthFail` 走异步队列、`failAuth` 发完立刻 `socket.close()` → **帧经常丢**。
   - 平板的配对码可能绑到**空 deviceId** 上 → 永远匹配不上。

   修法见 `docs/PAIRING-PLAN.md`「2026-12-24」小节；自测 `MfTest.exe auth`
   新增两条用例（AuthFail 帧 → **1~3 ms 立刻失败**、**不再回帧**）。

2. **认证失败要退避 30 秒**（`LinkSessionRunner.DelayBeforeRetryAsync`）：
   以前失败后 1~5 秒就重拨一次 —— 认证没过时这是**骚扰**（平板每次都被戳一下）。
   现在认证类失败（没配对 / 码不对 / 被限速）→ 等 30 秒；其它失败照旧 500ms→5s。

### 2. 协议端口 5000 → **50000**（可在桌面程序里改）

- 5000 太容易被别的软件占用（占用后的现象是"连不上"，极难定位）。
- 新配置项 **`Port`**（默认 50000）**一个值管三个方向**：平板 listen / 电脑 listen /
  电脑拨号 / `adb forward` 隧道目标端口。旧的 `WifiPort` 字段保留但**不再生效**。
- 桌面程序「连接方式」页新增**端口**输入框（`Main_Link_Port`），改完立刻生效。
- 安卓端 `ProtocolPorts.TCP = 50000` / `DISCOVERY = 50001`；
  `PortsTest` 把这两个数字钉死（两端必须同时改）。
- ⚠️ 两端没有共享代码 —— **改端口必须两端同时改**，否则 USB 能连、WiFi 连不上。

### 3. 选屏被"看门狗"吃掉（选了主屏又自动回副屏）

- 看门狗（`DisplayWatchdog`，每 3 秒）判"采集目标过期"后**按配置重新解析**，
  而配置里的 `DisplayId`（副屏标识）还指着虚拟屏 → **每 3 秒弹回副屏**。
- 修法（三处一起）：
  1. `CaptureTargetFactory` 的选屏顺序改成 **名字 → 序号 → DisplayId(副屏)**
     （原来 DisplayId 排最前）。
  2. 看门狗找"当前那块屏"时**先按配置里的名字**找，别一律按 DisplayId。
  3. **平板上选屏会落盘**（代理侧 `SelectDisplayRequested` → 写 `screenlink.json`），
     不落盘的话看门狗永远按旧配置把你弹回去。
- 「配置里的副屏标识已更新」那段**只在配置要投的就是虚拟屏时才改**
  `DisplayName/DisplayIndex`（否则会把用户选的主屏覆盖掉）。

### 4. 副屏卡片：一键安装驱动 / 一键转成副屏 ⇄ 转成主屏

- **驱动装了就不再显示「一键安装」**（`BtnInstallVdd` → `Visibility.Collapsed`）。
- **已经是扩展副屏时**，那个按钮变成「**转成主屏**」（`internal-display.flag` →
  代理执行 `DisplayTopologyManager.SwitchToInternal`，并把采集源切回"整个桌面"）。
  ⚠️ 不切回采集源的话，目标还指着已经不存在的虚拟屏 → 全黑；
  而且看门狗会以为"屏掉了"又自动切回扩展（等于撤销用户的选择）。

### 5. 托盘「启动/停止服务」不该弹 UAC（2026-12-24 22:0x 修）

现象：托盘右键「停止服务」点了没反应；就算真停了，20 秒后又自己起来。

三个原因叠在一起：

1. **界面没有启停服务的权限** —— 界面是**服务用用户令牌拉起来的**
   （托盘图标要出现在用户的任务栏通知区里），不是 SYSTEM，
   所以 `sc stop` 直接拿到「拒绝访问」(OpenService 失败 5)。
   → 修法：服务在启动时给**当前登录用户**单独加一条 SDDL ACE
   （`CCLCSWRPWPDTLOCRRC` = start/stop/change-config），
   托盘里启停就是秒回、**不用 UAC**。
   ⚠️ 只给**这一个用户**（用 SID），不给 "Authenticated Users"（那包含网络登录的人）。
   ⚠️ SDDL 里的账号名**必须用 SID**：中文账号名经命令行传给 sc.exe 会被按 ANSI 码页
   转换 → 报 1337「指定的账户不存在」。
   ⚠️ ACE 要插进 **DACL 段**（`D:(...)`）末尾，不是整个 SD 末尾 ——
   后面还有 `S:(...)`（SACL），插那儿报 1804「指定的数据类型无效」。
2. **服务被强杀 → 被当成"失败" → 恢复动作把它拉回来** ——
   服务进程里有些常驻线程不会自己退出，`sc stop` 之后 SCM 等一会儿就**强杀**它。
   → 修法：**服务自己在 `StopAsync` 里先清掉失败恢复动作**
   （`sc failure ... actions= ""`；普通用户改不了这个配置，只能服务自己来），
   启动时再把恢复动作装回去（`ArmFailureRecovery`）。
3. **没有反馈** —— 以前只在日志里留一行字，托盘这边毫无动静。
   → 修法：成功/失败都弹**托盘气泡**；并且 `sc` 失败码 5（拒绝访问）时
   **自动退回提权子进程**（`ScreenLink.exe --service-control stop|start`），
   老版本装的机器（没有那条 ACE）也还能用。

实测（普通用户身份，无 UAC）：`sc stop` → 35 秒后仍是 Stopped（没被拉回来）→
`sc start` → Running，失败恢复动作自动装回。

### 6. 副屏卡片的按钮是**双态开关**（2026-12-24 22:3x 改）

「扩展副屏 ⇄ 转成主屏」是**同一个按钮的两个功能**，互相转换：

| 当前状态 | 按钮显示 | 点击后 |
|---|---|---|
| 没扩展（Single / InternalOnly / Clone） | 一键切换为扩展副屏 | 扩展副屏（`extend-display.flag`）|
| 已经是 Extend | 转成主屏（只用主屏） | 收回扩展（`internal-display.flag`）|

- ⚠️ **切换落地之前按钮保持禁用**（显示「正在切换…」）：
  切换要几秒（可能要重启虚拟屏设备节点），这期间再点一下就会和上一次操作
  打架（flag 互相覆盖、状态错乱）。
  → 用「待办状态」实现：点完挂上 `_pendingExtendAction`，
  **等健康文件确认了新拓扑**才解除待办、重新启用、并把按钮换成**另一个功能**。
- ⚠️ 待办最多等 45 秒，超时（代理挂了 / 健康文件不更新）就放弃待办、
  把按钮放回去并记一条日志 —— 别让按钮永远灰着。
- 状态必须取**代理会话**的（健康文件里的 `DisplayTopology`）：
  界面进程枚举的是自己会话（RDP）的显示器，看到的不是那块副屏。
- 实测（服务端 flag 路径）：`internal-display.flag` → 拓扑变 `InternalOnly`；
  `extend-display.flag` → 拓扑回 `Extend`；两个方向都通。

## 十一、2026-12-25：画面"一层雾"的根因 + 一轮全面体检

### 1. "一层雾"= 码流说的和数据做的不一致（已修）

**现象**：平板上的画面像蒙了一层雾，黑不黑、白不白，文字发灰。

**根因**（用 `MfTest.exe` 默认命令编一段真实码流 + 解析 SPS 证实的）：

| 环节 | 实际情况 |
|---|---|
| Windows RGB→YUV（`ScreenCapture.BgraToNv12`） | **全范围 0~255** + BT.709 |
| 微软 H.264 编码器写进 SPS 的 VUI | `video_full_range_flag=0`（**有限范围 16~235**）、不声明矩阵 |
| 安卓 `MediaFormat` | `KEY_COLOR_RANGE=FULL` + `BT709` |

解码端拿到两个互相矛盾的信号，不同芯片选边：信 VUI 的把 0~255 当 16~235 还原 → 对比度失真、发灰。

**走过的弯路**：先试了 `CODECAPI_AVEncVideoNominalRange / ColorPrimaries / ColorTransfer / ColorMatrix`
四个 ICodecAPI —— 微软软件编码器全部返回 `E_NOTIMPL`。媒体类型上的 `MF_MT_VIDEO_NOMINAL_RANGE`
它收下但不往码流里写。代码保留（硬件编码器可能支持），但软件编码器得换路子。

**修法**：`Media/SpsVuiPatcher.cs` —— 在 `H264Encoder.Encode` 输出处**改 SPS 的 VUI**：
`video_full_range_flag` 置 1，补上 `colour_description`（primaries=1 / transfer=5 / matrix=1，都是 BT.709）。
SPS 会变长 3 字节左右，位级重新对齐 + 重新加防竞争码；已是目标值的原样返回（幂等）。
安卓端补了 `KEY_COLOR_TRANSFER=SDR_VIDEO`，和 VUI 完全一致。

**怎么验证**：
```powershell
cd windows\MfTest\bin\Release\net8.0-windows\win-x64
.\MfTest.exe                       # 默认命令会写出 test-output.h264
python D:\Temp\opencode\sps-vui.py test-output.h264
# 期望：video_full_range_flag=1, colour_description_present=1, primaries=1, transfer=5, matrix=1
```
安卓端是从码流里自己拆 SPS/PPS 建 `csd-0` 的，所以 Windows 这一处改完，平板拿到的一定是修正过的。

> 参考做法：Sunshine 的 `encoderCscMode`（range + matrix）和 Moonlight 的
> `KEY_COLOR_RANGE/STANDARD/TRANSFER` —— 都是"码流写清楚 + 客户端声明一致"。

> ⚠️⚠️ **2026-12-25 补充**：range 这半句确实生效了，
> 但 **matrix 那半句没生效**（解码端不认 VUI 的 matrix_coeffs）——
> 详见 4.8。**别以为"声明对了颜色就对了"。**

### 2.1 真正把副屏改回主屏的元凶：**平板端的选择**（已修）

设置界面的下拉框那个坑修掉之后，配置里 `DisplayName` 还是会被改回 `\\.\DISPLAY1`。
日志抓到了真凶：

```
[13:26:30] 平板切换了投屏源，已保存：screen
[13:26:30] 平板切换了投屏源，已保存：display（\\.\DISPLAY1）
```

**平板每次连上都会把它的"投屏源"选择发过来**，而它记的是**序号**。
两个坑叠在一起：

1. **代理用重新枚举的列表解析平板回的序号**（`Program.cs` 的 `SelectDisplayRequested`），
   而那个序号是相对"我们发给平板的那份列表"的 ——
   虚拟屏设备节点一改名（`\\.\DISPLAY53` → 57 → 76 …），重新枚举后同样的序号就指向另一块屏
   → 平板"没动"的选择被悄悄改成主屏。
   → 改成按**我们发出的那份列表**（`_agentDisplays`）解析。
2. **平板端收到新列表时按序号重新匹配**，匹配不上就退到列表第一项（= 主屏/整个桌面）。
   → 改成先按**设备名**匹配，再按序号，最后**优先副屏**（本产品的默认投屏对象）。

> 顺带：设备节点每重启一次就改名（`\\.\DISPLAY10` → 11 → … → 76，本机已经到 76 了），
> 这是"副屏身份"不稳的根源 —— 认副屏要认 `DeviceId`（`Root\MttVDD`），别认名字。

### 2. "副屏被吃掉"的真正源头：设置界面的下拉框（已修）

`screenlink.json` 里 `DisplayName` 一直被改回主屏 `\\.\DISPLAY1`，而 `DisplayId` 指着虚拟屏 ——
两边矛盾，按"名字→序号→DeviceId"的顺序就投了主屏。

**源头不在代理，在界面**：`InitDisplayCombo` 的默认项是"第一块已连接的显示器"（= 主屏）；
配置里名字/序号为空时界面选不中任何项，就停在默认项上，**一保存就把主屏的名字写回配置**。

修法：下拉框加一项「副屏 · 自动（跟随虚拟显示器）」（`DisplayChoice.Index == -2`）。
配置"无名字 + 无序号 + 有 DeviceId"时选中它；保存时写 `DisplayIndex=-1 / DisplayName=""`，
让代理按**稳定的 DeviceId** 去找虚拟屏（`\\.\DISPLAYxx` 每次设备节点重启都会变，名字不可靠）。

### 3. 顺手修掉的

- **健康文件原子写**（`SessionCatalog.WriteHealth`）：每秒写、界面每秒读，以前直接 `WriteAllText`，
  读到半截 JSON 会让 `_lastHealth` 瞬时为 null。现在 `.tmp` + `File.Move(overwrite)`。
- **FileAck 回执失败不再静默**（`Agent Program.cs`）：落盘失败后回"空 Ack"这一步若也失败，
  平板要等 120 秒超时 —— 现在记一条日志。
- 两处 `GetAwaiter().GetResult()` 改成 `await`（`TryRescanDisplays` / `PruneDeadPeersAsync`，后者把释放挪到锁外）。
- `ServiceOptions.WifiPort` 标 `[Obsolete] + [JsonIgnore]`，去掉代理里对它的变更检测。
- 编译警告：`ParsePortBox(string? text)`；DPI 从两个 app.manifest 挪到 csproj。
- `AGENTS.md` 两个 `## 六、` → 第二个改成 `## 六之二、`。

### 4. ⚠️ 一个差点犯的错：本地化"死文案"是误报

静态扫描 `Loc.Get("...")` 发现 92 个 key 没被引用 —— **差点删掉**。
实际上它们是通过 `LabelKey` / `_statusTextKey` / `BookPageTitleKeys` / `QualityPresets[].HintKey`
这类**变量**引用的。`MainWindow.xaml.cs` 里 `Loc.Get(变量)` 有 30 多处。
**规则**：删本地化 key 之前必须用运行时手段（`verify-i18n.ps1` 跑一遍所有页面）确认，静态扫描不算数。

### 4.7 「平板上的画面不如主机屏鲜艳」（2026-12-25 查清）

参照物是**主机屏幕**时，两条链路天然不对称：

```
主机屏：  BGRA ─────────────────────────────→ 面板
平板：    BGRA → YUV(4:2:0) → H.264 → YUV → RGB → 面板
```

中间每一步都只能掉信息。但**掉了多少是可以测、可以调的**，
别把"部分正常"当成"就这样"。

#### 真正的原因（三个，按影响排序）

| # | 原因 | 实测 | 修法 |
|---|---|---|---|
| 1 | **采集被降到了 80%** —— 桌面 2880×1800 被 `MaxHeight=1440` 卡成 2304×1440，平板再 1:1 显示 → 界面元素只有主机屏的 **80% 物理大小**，观感上就是"小一号、发闷" | 健康文件 `Width:2304`；平板 `upscale=1.0`（1:1 摆着但小） | `MaxWidth/MaxHeight` → 2880/1800 → 推流 2880×1792，平板 `upscale=0.946`（不放大） |
| 2 | **画质那一档其实没开满** —— `CommonQuality` 只开到 86/100 | 代理日志「质量等级 → 86/100」 | `EncoderQuality` 22 → 12 → 96/100（见下） |
| 3 | **配置被"损坏恢复"重置成默认值** —— 上面两条都是重置的副作用（默认值 `MaxHeight=1440` / 码率 16M，**不是**调好的值） | 见 AGENTS.md 4.6 的坑 #3 | 已修（不再重置），并把值恢复成调好的那套 |

> ⚠️ **教训**：配置被"损坏恢复"重置过一次之后，画面质量的回归**看起来像编码问题**，
> 其实是配置回到了默认值。以后遇到"画质突然变差"，**先读配置**（`MfTest.exe cfgtool --show`），
> 别急着调编码器。

#### ⚠️ 微软软件编码器**大部分支持 ICodecAPI**（旧结论"不支持"是错的）

实测（代理日志里的 HRESULT）：

| 属性 | 结果 | 备注 |
|---|---|---|
| `RateControlMode`（ICQ/CBR/VBR） | ✅ `0x00000000` | 码率控制方式**能设** |
| `MeanBitRate`（目标码率） | ✅ | 能设 |
| **`CommonQuality`（0~100）** | ✅ | **画质这一档是活的**（默认 70） |
| `LowLatencyMode` / `DefaultBPictureCount` / `H264CabacEnable` | ✅ | 低延迟、0 B 帧、CABAC |
| `VideoProfile` | ❌ `0x80004001` E_NOTIMPL | High Profile 设不进去 |
| `MaxKeyframeDistance`（GOP） | ❌ E_NOTIMPL | GOP 设不进去 |
| 4 个色彩 API（NominalRange / Primaries / Transfer / Matrix） | ❌ E_NOTIMPL | **所以只能靠改 SPS 的 VUI**（`SpsVuiPatcher`） |

⇒ `EncoderQuality`（1~51，越小越清晰）会换算成 `CommonQuality = 108 - QP`（钳在 65~98）：
`22 → 86/100`，`12 → 96/100`。**要更鲜艳/更锐就把 `EncoderQuality` 调小**。

#### 这台机器上**硬件编码器全都用不了**（别再推荐换硬件）

`MfTest.exe hwenc` 实测：

| 编码器 | 结果 |
|---|---|
| NVIDIA H.264 / AV1 / HEVC Encoder MFT | `ActivateObject 失败 0x8000FFFF` |
| AMDh264Encoder / AMDh265Encoder / AMDav1Encoder | `0xC00D6D77`（MF_E_TRANSFORM_ASYNC_LOCKED，连输入类型都拿不到） |

⇒ 只能用微软软件编码器，**QP/QP 上限是它的默认值**，
"换硬件编码器"在这台机器上不是可选项（那台 Intel N150 机器上 QSV 同样不可用）。

#### 剩下这些是**改不了**的（认了就行）

* **H.264 的 4:2:0 色度子采样** —— 色度只有亮度的一半分辨率，
  彩色文字/小图标必然掉一点饱和度。Windows 端无解（4:4:4 硬件编码器和安卓解码器都不支持）。
* 8 bit（桌面 8-bit RGB → YUV 4:2:0 8-bit）。

#### 排查工具

```powershell
cd windows\MfTest\bin\Release\net8.0-windows\win-x64
.\MfTest.exe cfgtool --show            # 读当前配置（密码从 stdin 读）
.\MfTest.exe cfgtool --set Sharpen=0.35
.\MfTest.exe hwenc                      # 硬件编码器能不能用
```

⚠️ `cfgtool` 的密码从 **stdin** 读（不进命令行 —— 命令行里别的进程能看见），
改完会把配置密钥重新交接给服务（否则服务读不懂加密后的配置）。

### 4.9 连接审计日志（来源 IP / 连接时间 / 连接时长 + 配对操作）

`%ProgramData%\ScreenLink\logs\audit-YYYYMMDD.log`（按天分文件），一行一条：

```
2026-12-25 20:26:58  配对成功      传输=-       来源IP=127.0.0.1  设备=Xiaomi Pad 6S Pro 12.4
2026-12-25 20:26:58  连接建立      传输=usb     来源IP=127.0.0.1  设备=Xiaomi Pad 6S Pro 12.4  认证=通过
2026-12-25 20:31:12  连接结束      传输=usb     来源IP=127.0.0.1  设备=Xiaomi Pad 6S Pro 12.4  时长=4分14秒
```

- 写入点：`LinkSessionRunner`（WiFi 平板连入 / USB 隧道两条路）+ 配对成功/失败两处。
- ⚠️ **配对码本身不记**（只记成功/失败）—— 审计日志在配置目录里（普通用户可读），
  记配对码等于把凭据写在半公开的地方。
- 界面：托盘右键「审计日志…」（独立窗口，只读）+ 命令行 `ScreenLink.exe --audit-log`。
- 写日志**绝不能影响主流程**：异常全吞（`ConnectionAudit.Write` 里 try/catch）。

### 4.10 DXGI 在"有虚拟屏的机器"上原生崩溃 → 有虚拟屏就整块不用 DXGI

**症状**：Agent 进程每 ~7 秒崩一次（`0xC0000005` = 原生 AV，.NET Core 抓不住），
服务重启 5 次就放弃 → **平板黑屏**。

**为什么之前的"跳过挂虚拟屏的那个适配器"不够**（2026-12-25 实测）：
崩在**别的适配器**上（这台机器 AMD + NVIDIA 两块，虚拟屏挂其中一块）。
而且**坐标判定也不可靠**：采集目标是**相对该显示器**的 (0,0)，
而显示器在虚拟桌面上的位置是 (2880,0) —— 用绝对矩形判"包含"永远不命中。

**修法**：**本机只要挂着虚拟显示器（IddCx）就整块不用 DXGI**（`DxgiCapture.TryCreate` 里
先查 `ScreenCapture.ListDisplays()`，有虚拟屏就 `return null` → 上层退回 GDI BitBlt）。

代价：有虚拟屏的机器上**物理屏也跟着走 GDI**（实测 ~17 ms/帧，1080p ≈ 58 fps，够用）。
而 GDI 在虚拟屏上**反而更快**（60 fps vs DXGI 40~42 fps，第九节）⇒ 这不是退而求其次，是更优解。

> 另有应急开关 `SCREENLINK_NO_DXGI=1`（环境变量）→ 完全禁用 DXGI。

### 4.11 服务「模式总控」：session0 模式以前是**进死胡同**

`Source=session0`（**默认值**）时服务走的是 session0 采集路径，而那条路径**直接 `return`** ——
主循环（重读配置 / 起 Agent / 取密钥）**永远不跑**。后果：

- 用户在界面里把采集源改成"副屏"**不生效**，Agent 也起不来（只能重启服务）；
- 更糟的是**死锁**：配置读不出来 → 退回默认值 `session0` → 进这条路 →
  这条路又永远不取密钥 → 永远读不出配置（§4.6 那个坑）。

**修法**：两种模式进同一个「模式总控」循环，任一模式发现配置变了就退出、由总控重选：

```csharp
while (!stoppingToken.IsCancellationRequested)
{
    RefreshServiceConfigKey();
    bool wantSession0 = _options.Enabled && _options.Source == "session0";
    if (wantSession0) { await RunSession0ModeAsync(ct); continue; }   // 内部盯着配置，变了就 return
    await RunAgentModeAsync(ct);                                     // 同上
}
```

实测：改 `Source=display` → 服务**几秒内自己切过去并把 Agent 拉起来** ✓（以前必须重启服务）。

### 4.12 平板端：输入配对码后按回车会点到「取消」

`AlertDialog` 的初始焦点常常落在**按钮**上，输入法的「回车」（`IME_ACTION_DONE`）
就走成了**取消** —— 用户输完码一按回车，配对框直接关掉。

**修法**（配对码对话框 + 自动登录对话框都改了）：
1. 输入框 `isFocusableInTouchMode = true` + `requestFocus()`（先拿到焦点）；
2. `imeOptions = IME_ACTION_DONE` + `setOnEditorActionListener` → **显式转成「点确定」**；
3. 两个按钮 `isFocusable = false`（回车/方向键不该落到「取消」上）；
4. 对话框显示时 `SOFT_INPUT_STATE_ALWAYS_VISIBLE`。

⚠️ 注意：`AlertDialog` 的 positive 按钮如果被**自己接管**（输错不关窗），
默认的「回车 = dismiss」就等于"输了码什么都没发生" —— 必须显式接管。

### 4.13 代理 CPU 高：实测归因 + 能降的手段（2026-12-25）

#### 先说结论

* **代理（ScreenLink.Agent）= 3.3 个核 / 16 核 = 整机 20%**（2880×1792 副屏、26~29 fps 时）。
* **一半是"读屏"，一半是"编码"**，两个都 **∝ 像素数 × 帧率** —— 没有任何"浪费"可省。
* **WMI 那点占用（0.25~0.30 核）不是 ScreenLink 造成的**（项目里**零 WMI 用法**：
  没有 `System.Management`、没有 `ManagementObject`）。那是 **任务管理器**查性能计数器
  走 WMI 的 `wmiprov.dll` 干的，再加上我自己用 `Get-Counter` 诊断时撑起来的那部分。

#### ⚠️ 测进程 CPU 千万别用 `Get-Counter`（会自伤）

`Get-Counter '\Process(*)\...'` / `'\Thread(*)\...'` 走的是 **PDH → WMI 的 wmiprov.dll** →
**测量本身就把 wmiprvse 撑到 1.5~2%**，而且线程计数器一查就是几百个实例、几秒一次。

**正确做法**：`GetProcessTimes` P/Invoke（`PROCESS_QUERY_INFORMATION`）→ SYSTEM 进程也能读，
**测量零开销**：

```csharp
[DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
[DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out FILETIME c, out FILETIME e,
                                                                out FILETIME k, out FILETIME u);
```

⚠️ `PROCESS_QUERY_LIMITED_INFORMATION`（0x1000）**不够** —— `GetProcessTimes` 要
`PROCESS_QUERY_INFORMATION`（0x400），非管理员读不了 SYSTEM 进程 → 得提权。
（`Get-Process` 的 `TotalProcessorTime` 对 SYSTEM 进程返回**空**，不是 0 —— 别当成"没占 CPU"。）

#### 归因（这台机器，2880×1792，26~29 fps）

| 项 | CPU |
|---|---|
| **代理合计** | **3.3 核（整机 20%）** |
| ├ GDI BitBlt 读虚拟屏（2 个采集线程） | ~1.4 核 |
| ├ BGRA→NV12 转换 | ~0.2 核 |
| └ 微软**软件** H.264 编码（2880×1792） | ~1.7 核 |

#### 为什么读屏这么贵（`DcBench` 在**代理会话**里实测，虚拟屏 7680×1200）

```
1) BitBlt +CAPTUREBLT     77.6 ms
2) BitBlt 不带 CAPTUREBLT  77.1 ms
3) GetDIBits(屏幕 DC)      失败（0/20）
4) CreateDC("DISPLAY")     77.6 ms      ← 显示 DC 也一样慢
5) 显示器 DC               没找到
6) BitBlt 小区域 320×240    9.7 ms      ← **固定开销 ~10 ms**
7) StretchBlt 1:1          81.4 ms
8) DIB 内存 → 托管数组      3.3 ms / 35 MB  ← 内存本身很快（10 GB/s）
9) DXGI 桌面复制            不可用（原生崩溃）
```

⇒ **没有更快的 API**：DXGI 一访问 IddCx 输出就**原生崩溃**（0xC0000005）、
`GetDIBits` 直接失败、显示 DC / `StretchBlt` 一样慢。
⇒ 成本模型 = **固定 ~10 ms + 每像素 8.4 ns（≈100 MB/s）**
⇒ 只能靠**少读像素**（降分辨率）或**少读次数**（降帧率）来降。

⚠️ 顺带纠正一条旧结论："GDI 在虚拟屏上反而更快（60 fps vs DXGI 40~42）" 是在 **1920×1072** 下测的；
到了 2880×1792，GDI 每次 blit 要 **55~65 ms**，DXGI 的崩溃问题才显得致命。

#### 能降的手段（**全部实测**，零开销测量法）

| 配置（采集 2880×1792） | 代理 CPU | 实际 fps | 代价 |
|---|---|---|---|
| Fps=60（Sharpen 0.5 / Q12） | **3.98 核 / 24.9%** | 24~29 | 基准 |
| **Fps=20（Sharpen 0.5 / Q12）** | **3.10 核 / 19.6%** | 20 | 轻微顿 |
| Fps=15（Sharpen 0 / Q22） | **1.99 核 / 12.5%** | 15 | 滚动变顿 + 画质降 |
| Fps=20 + 流分辨率 2304×1440 | 2.80 核 / 17.5% | 20 | 字略糊 |
| 「省电」档 1280×720 @ 15 | ~1 核 | 15 | 平板放大 1.59× → 糊 |

⇒ **CPU ≈ 0.15 核/帧**（读屏 + 编码都按帧算）⇒ **帧率和像素数是两个等价的杠杆**。
⇒ 顺带量出：**锐化（Sharpen 0.5）+ 画质档（Q12 vs Q22）≈ 0.7 核**。

⚠️ `Sharpen=0.5` + `EncoderQuality=12` 是"要鲜艳、要锐"时调出来的，
降它们能省 0.7 核，但正是为了解决"平板上偏灰"才拉上去的 —— 别顺手关掉。

#### 🐛 两个真 bug（修了 CPU 才真的降得下来）

**① 分辨率上限被代理"抬"掉了 → 界面下拉和「省电」档位全是摆设**

`AgentSecondaryDisplay.ApplyAsync` 以前是：

```csharp
if (options.MaxWidth  < width) { options.MaxWidth  = width; }   // ← 往上抬！
if (options.MaxHeight < height) { options.MaxHeight = height; }
```

看着像"别让上限比屏幕小"，实际后果是：
**用户选的分辨率上限（界面下拉 / 「省电」档位 1280×720）被抬到副屏原生分辨率**，
抬完还**写回配置** → 用户的设置被悄悄改掉 → 界面显示「1080p」但实际在推 2880×1800
→ **CPU 一点都降不下来**。

现在改成 **上限就是上限**：

```csharp
int userMaxWidth = options.MaxWidth;      // 用户自己设的（0 = 不限）
if (options.MaxWidth  <= 0) { options.MaxWidth  = width; }    // 只有「不限」才跟随副屏
if (options.MaxHeight <= 0) { options.MaxHeight = height; }
```

且**只把"用户本来就限了"的值写回配置**（推导出来的值不写），
否则「不限」会被固化成硬编码，界面再也选不回「跟随」。

**② DXGI 每 2 秒重探一次**（本机有虚拟屏就注定不可用）
→ 白花一次适配器枚举 + 刷两条日志（日志每 2 秒长一行）。
现在识别到"本机有虚拟显示器"就**不再重试**（参数变了才重新判定），
而且判定挪到**建 DXGI 工厂之前**（`SafeListDisplays()` 先做）。

#### 背压：别去采没人要的帧（`ThreadedCapture`）

采集线程按目标帧率独立跑（2 线程 → 最高 2×TargetFps），而发送端 40 ms 才取一帧，
**中间的帧全被丢掉**（`TryTakeFrame` 只取最新的一帧）。
以前这些被丢的帧，BitBlt + BGRA→NV12 + 锐化**全白做了**。

现在：已交付但还没被取走的帧 ≥ 2 就**等**（`Monitor.Wait`，消费端取走时 `Pulse` 唤醒）。
采集速率自动跟着消费速率走 —— 消费端慢，采集线程就歇着。

⚠️ 在**本机**（GDI 读屏是瓶颈、线程本来就跑满）收益不大，
但**有虚拟屏 → DXGI 不可用 → 走 GDI** 的机器上，
DXGI 那条路会按**显示器刷新率（120 Hz！）**出帧 → 不挡住的话一秒白采 120 帧。

#### ⚠️ 改完 Core 一定要 `--no-incremental` 重编（本次踩了）

编辑工具写文件后的 **mtime 可能比上一次的编译产物还早** → MSBuild 判定"不用编" →
**装上去的还是老 dll**（本次：以为部署了新二进制，其实 `ScreenLink.Windows.Core.dll`
还是 20:25 的旧版 → 测出来"部署前后 CPU 一点没变"）。

```powershell
dotnet build ScreenLink.Windows.Core\ScreenLink.Windows.Core.csproj -c Release --no-incremental
```

**验证部署到位**（别信时间戳，信内容/行为）：
比较构建产物与安装目录的**哈希**，或看行为特征
（本次用"日志里『整块不走 DXGI』出现几次"来确认修复生效）。

⚠️⚠️ **另一个部署坑：界面进程（`ScreenLink.exe`）一直开着**，
它加载着 `ScreenLink.Windows.Core.dll` → **复制会失败**（文件被占用）→
`Copy-Item` 报错被吞掉 → **装上去的还是旧 dll**。
⇒ 部署前必须把 `ScreenLink` / `ScreenLink.Agent` / `ScreenLink.Service` **三个都停掉**，
复制完**比对 SHA256** 再启动服务。

（本次就是连续踩了这两个坑：一开始"部署后 CPU 一点没变"，
根因就是 Core.dll 是旧的 —— 文件时间戳还停在 20:25。）

### 4.14 代理 CPU 降载：静止时"整循环降速"（2026-12-25 实测落地）

#### 目标与结果（16 核机器，虚拟屏 2880×1792）

| 状态 | 改之前 | 改之后 |
|---|---|---|
| 静止（桌面不动） | 3.98 核 / 整机 24.9% | **0.85 核 / 5.3%** |
| 活跃（鼠标在动） | ~4 核 | **2.51 核 / 15.7%** |

流仍然是 **2880×1792 @ 20fps**、画质参数不变（Sharpen 0.5 / Q12）。

#### 做法：画面静止 → **整个循环降到 5 fps**（采集+编码+发送一起）

```csharp
// 循环节奏
double effectiveIntervalMs = _screenStatic ? StaticFrameIntervalMs /*200ms*/ : FrameIntervalMs;
// 采集的目标帧率
int captureFps = _screenStatic ? 1000 / StaticFrameIntervalMs : Fps;
```

静止判定用**逐字节比对**（NV12 7.7 MB 的 memcmp ≈ 0.8 ms，可忽略）：
连续 1 秒"没变" → 进静止模式；一变 → 立刻回全速。
另外：**平板一有输入（触摸/按键）立刻退出静止模式**（`OnInput` 里置位）→ 操作零延迟。

省下来的是两笔最贵的开销：**BitBlt 读虚拟屏 44~65 ms/帧** + **微软软件 H.264 编码 ~7 ms 墙钟 / 几十 ms CPU**。

#### ⚠️⚠️ 踩过的坑：**P 帧不能重发**（会漂移出彩色噪点）

第一版做的是"画面没变 → **跳过编码** → **重发上一帧的编码结果**"。
CPU 立刻掉到 0.05 核，但平板上出现**满屏绿/品红噪点**，用户反馈"模糊"。

**原因**（码流语义错误）：
P 帧的残差是相对**编码器的参考帧**算的。解码器把它当参考帧反复解，
残差被**反复叠加** → 画面越来越偏 → 色度错位 → 彩色噪点。

⇒ **每一帧都必须真编码**，码流链（编码器参考 = 解码器参考）必须始终一致。
省 CPU 只能靠"降速"，不能靠"重发"。

（顺带：I 帧是自包含的，理论上可以重发；但它有 74 KB，
20 fps 重发 = 1.5 MB/s，收益不抵带宽。）

#### 其他同时修掉的

* **背压**（`ThreadedCapture`）：已交付但没被取走的帧 ≥ 2 就等（消费端取走时 `Monitor.Pulse` 唤醒）。
  本机（GDI 读屏是瓶颈）收益不大，但 **DXGI 机器上**是必需的
  —— 120 Hz 屏会让采集每秒白产 120 帧。
* **DXGI 每 2 秒重探一次**：本机有虚拟屏就注定不可用 → 识别到就不重试
  （判定挪到建 DXGI 工厂之前），顺带刷屏的日志也停了。
* **忙等去掉**：`WaitRemainder` 末尾的 `Thread.SpinWait(64)`（1~2 ms 死等）
  → 改成 `Thread.Sleep(1)`（进程已开高精度定时器，1 ms 分辨率够用）→ 线程睡着，不烧 CPU。
* **分辨率上限不再被代理"抬"掉**（见 4.13）：界面下拉和「省电」档位以前**全是摆设**
  （选了 1280×720，代理照样抬到副屏原生分辨率，还写回配置）。
* **`AgentSecondaryDisplay` 用过期内存配置覆盖磁盘**：它写的是**代理启动时**那份配置
  → 用户后来在界面改的帧率/分辨率被悄悄冲回旧值。
  现在写回时**以磁盘最新值为基准**，只改这次操作真的要改的字段。
* **协议加 `isVirtual` 位**（`DisplayList` 的 flags bit1）：
  平板端挑"副屏"以前用 `firstOrNull { !it.isPrimary }` → 在这台三屏机器上
  挑到了**那块 1920×1080 的独显屏**（而不是虚拟屏）→ 平板收到的流分辨率整个错了。
  现在协议带 `isVirtual`，平板按 **虚拟屏 > 面积最大的非主屏** 挑。

#### 这一轮**被实测否掉**的方案（别再试）

| 方案 | 实测结果 |
|---|---|
| 换 DXGI Desktop Duplication | **原生崩溃** 0xC0000005（IddCx 输出），显示 DC / StretchBlt 一样慢 |
| 硬件编码器（NVIDIA/AMD/Intel） | 全部失败：NVIDIA `ActivateObject` = 0x8000FFFF、AMD `ProcessMessage(FLUSH)` = 0xC00D6D77（无输入/输出类型）。**在 Session 1 里跑也一样**（我们的 Agent 本来就在 Session 1，`CreateProcessAsUser` 拉起来的）⇒ **不是 Session 0 隔离的问题** |
| `GetDIBits` 读屏幕 DC | 直接失败（0/20 成功） |
| `CreateDC("DISPLAY", 设备名)` 读虚拟屏 | 130.9 ms vs 屏幕 DC 120.9 ms（一样慢），内容完全一致 |
| 步长采样哈希代替逐字节比对 | 逐字节 memcmp 只要 0.8 ms，比采样哈希**还快**（7.7 MB 的 memcmp 是 SIMD 的）→ 没有必要冒险漏检 |

### 4.15 首个正式发布：v1.0.0（2026-12-25）

* **tag** `v1.0.0` → commit `b8cc3ae`（= 当时的 origin/main）
* **GitHub Release**：https://github.com/fogyisland/ScreenLink/releases/tag/v1.0.0
* **资产**（都带 `.sha256`）：
  `ScreenLink-1.0.0-win-x64.msi`（英文界面）、`ScreenLink-1.0.0-win-x64-zh-CN.msi`（中文界面）、
  `ScreenLink-1.0.0-android.apk`（平板端，通用包）、两个 `.wixpdb`（MSI 调试符号，排障用）
* **版本号单一来源**：`windows/ScreenLink.Windows/ScreenLink.Windows.csproj` 的 `<Version>`（1.0.0）
  —— MSI 文件名、APK 归档名都跟着它走，**改版本号后要重新 build-msi.ps1 + package-apk.ps1**。

发布前自检清单（照着做，别跳）：

1. `dotnet build`（改了 Core 一定要 `--no-incremental`！见 4.13）
2. `installer\build-msi.ps1`（含 `msiexec /a` 验证安装）
3. `D:\packageAPK\package-apk.ps1 -BuildType release`（**不要**带 `-Install` 就发版）
4. `git tag -a v1.0.0` + `git push origin v1.0.0`
5. `gh release create v1.0.0 --notes-file ... <资产>`（`gh` 需要代理时设 `HTTPS_PROXY=http://127.0.0.1:10810`）
6. 校验和自检：本地 `Get-FileHash` vs `.sha256` 文件 vs 从 GitHub 下载回来的那份，**三者一致**

### 4.16 全新安装验收（v1.0.0 → v1.0.1）：装完才暴露的两个 bug

#### 验收流程（可复用）

```powershell
# 1) 全部删干净（PC 端连配置/驱动 + 平板 App 也卸）
powershell -File tools\clean-uninstall.ps1 -RemoveApp
# 2) 装刚构建的 MSI（静默）
msiexec /i artifacts\ScreenLink-1.0.0-win-x64-zh-CN.msi /qn /norestart
# 3) 装平板 APK
powershell -File D:\packageAPK\package-apk.ps1 -ProjectDir ...\android -BuildType release -Install
# 4) 设配置 → 等代理起来 → 核对流/清晰度/CPU
```

验收结论：**全新安装 → USB 自动连上（免认证）→ 投流 2880×1792 @20fps → 画面文字锐利 → 代理 CPU 静止 0.85 核 / 活跃 2.51 核** ✓

#### 🐛 ① 静默安装默认装成「每用户」→ **服务不注册 → 装完完全不能用**

MSI 是双向包（`Scope="perUserOrMachine"`）：交互安装有选项页让用户选范围，
**静默安装（`/qn`）没有页面可问**，于是沿用 `INSTALLSCOPE` 的默认值 `"2"`（每用户）：

```
msiexec /i xxx.msi /qn
→ 装到 %LOCALAPPDATA%\Programs\ScreenLink
→ **不注册服务**（普通用户注册不了 SYSTEM 服务）→ 装完投不了屏
```

（实测 2026-12-25：`Program Files` 目录是空的、服务不存在、每用户目录 67 个文件。）

**修法**（`installer/ScreenLink.Installer.wxs`）：

* 静默安装（`UILevel <> "5"`）→ 强制 `ALLUSERS=1` + 清 `MSIINSTALLPERUSER` +
  **显式把 `INSTALLFOLDER` 指到 `[MACHINEPROGRAMFILES]\ScreenLink\`**
  （⚠️ 只翻 `ALLUSERS` 不够 —— MSI 早就把目录解析成每用户路径了，实测过）；
* 交互安装的**默认**也改成"为整台计算机"（`INSTALLSCOPE` 默认 `"2"` → `"1"`，
  用户明确要求：**默认就该是给所有用户装到 Program Files**）；
* 仍可显式装每用户版：`msiexec /i ... /qn ALLUSERS=2 MSIINSTALLPERUSER=1`。

> ⚠️ `tools/deploy-msi.ps1` 本来就带 `ALLUSERS=1` ✓ —— 所以这条只坑"手工静默安装"的人。

#### 🐛 ② 用户的设置被**别的进程**悄悄改回去（最难查的一类 bug）

**现象**：用户把 `Fps` 改成 20、`MaxWidth/MaxHeight` 改成 2880×1800，
**几秒后**磁盘上又变回 `Fps=60` / `2560×1440`；但 `Sharpen` / `EncoderQuality` / `Source` /
`SecondaryResolution` 都还是用户设的值 —— **只坏了一部分**。

**抓法（新加的诊断手段 ⭐）**：给 `OptionsStore.TrySaveCore` 加了一条写入审计 ——
每次写盘都往 `%ProgramData%\ScreenLink\logs\config-writes.log` 记一行：

```
2026-12-25 23:35:46.941 | proc=ScreenLink.Service | Fps=60 | Max=2560x1440 | Sharpen=0.6 | Q=22 | Source=session0 | Sec=1920x1080
2026-12-25 23:35:48.298 | proc=ScreenLink         | Fps=60 | Max=2560x1440 | Sharpen=0.5 | Q=12 | Source=session0 | Sec=2880x1800
```

⇒ 一眼看出**两个写者**、以及各自写了什么 ⭐（没有这个日志，这个 bug 能查一整天）。

**根因（两个）**：

1. **WPF 界面（`ScreenLink.exe`）拿着"启动时读到的旧值"写回整份配置**：
   `SaveOptionsToDisk` 里 `o = OptionsStore.Load()`（读盘是新的 ✓），
   但紧接着**用界面控件的值覆盖十几个字段** —— 而控件的值是**界面启动时**加载的，
   别的进程之后改的配置它不知道 ✗。
   * 修法 1：界面的 2 秒轮询里发现**配置文件被外部改过**（mtime+长度变了）
     → 重新读盘刷新控件（`ReloadIfConfigChangedOnDisk`）。
   * 修法 2（关键）：磁盘变了就**丢弃待保存的编辑**再刷新 ——
     以前"有待保存就先让它存完"，那个待保存里装的正是**旧控件值**，一存就盖回去。
2. **`OptionsStore.Load()` 自己会写盘**（缺配对凭据时把**整份内存配置**写回去）——
   任何一次拿到偏旧内容的 Load 都会把用户设置冲掉。
   * 修法：只在**配置确实损坏**（recovered）时才用默认值整体写回；
     「只是缺配对凭据」→ **只把这两个字段合并进去**（在跨进程锁内）。

#### ⭐ 配套：配置的**跨进程写锁**（`OptionsStore.TryUpdate`）

服务(Session 0) / 代理(Session 1) / 界面 / cfgtool **四个进程**都写同一个 `screenlink.json`，
各自「Load → 改 → TrySave」→ **谁 Load 早、Save 晚谁赢**。

* 加了**跨进程文件锁**（`%ProgramData%\ScreenLink\config.lock`，`FileShare.None`）：
  ⚠️ **不能用命名互斥量** —— 它按**会话**隔离，服务在 Session 0、代理/界面在 Session 1，
  根本不是同一个命名空间。
* 加了 `OptionsStore.TryUpdate(mutate, out error)`：**在锁内** Load → 改 → 存，
  而且**读不到配置就绝不写**（否则会用默认值覆盖用户的文件 —— AGENTS.md 4.6 的老坑）。
* 所有"自动写配置"的地方（代理的副屏同步 / 显示看门狗 / 平板切屏请求 / cfgtool）都改用了它。

> ⚠️ `TryUpdate` 里 mutate 是在**锁内重新读到的**对象上改 ——
> 所以调用方拿着旧内存副本也冲不掉用户设置 ✓

### 4.17 📌 待办（2026-12-25 收工时的状态，明天接着做）

**已完成并验证**：
* 代理 CPU 降载（4.14）：静止 0.85 核 / 活跃 2.51 核，流仍是 2880×1792 @20fps。
* 全新安装验收（4.16）：删除 → 装 → 投流 → 清晰度 → CPU，全链路 OK。
* 静默安装默认范围（4.16 ①）：静默安装现在正确落到 Program Files + 注册服务 ✓（已实测）。
* 配置被覆盖的根因与修法（4.16 ②）：写入审计日志 + 跨进程锁 + `OptionsStore.TryUpdate`。

**还差最后一步验证（明天做）**：

1. ⭐ **「界面开着时配置不再被冲掉」的端到端复测**
   * 上一轮被中断了：UI 修复（发现磁盘变了就丢弃待保存 + 刷新控件）已编译进 23:38 的 MSI，
     但**装上之后的复测没跑完**。
   * 做法：装 v1.0.1 的 MSI → **把界面开起来**（`ScreenLink.exe --tray`）→
     用 `MfTest.exe cfgtool --set Fps=20 --set MaxWidth=2880 --set MaxHeight=1800` 改配置 →
     盯 80 秒 → 配置**必须不变**（Fps 仍 20 / MaxW 仍 2880）。
   * 判据：`%ProgramData%\ScreenLink\logs\config-writes.log` 里应该只有 cfgtool 那一行
     （+ 界面因刷新而写的行，且内容与磁盘一致）。
2. ⭐ **确认投流与清晰度没被这两天的改动影响**：流 2880×1792 @20fps、平板文字锐利、
   代理 CPU（静止/活跃）各测一次。
3. **平板端「色彩模式」下拉 + 原样色块对照条**（4.13 做的）**还没做实机验证**：
   装好后打开设置面板 → 逐个切色彩模式 → 看平板上的画面哪个最鲜
   （已知：App 自绘的纯红在屏上是 (234,51,35)，灰阶完全准确 ⇒ 偏灰是**平板显示侧**的）。

**这一轮踩过的坑（别再踩）**：
* `msiexec /i ... /qn` **必须带 `ALLUSERS=1`**（或用新 MSI 的默认）——否则装成每用户版、服务不注册。
* **改完 Core 一定要 `dotnet build --no-incremental`**：编辑工具写的 mtime 可能比上次的
  编译产物还早 → MSBuild 判定"不用编"→ 装上去的还是旧 dll（本次踩了两次）。
* **部署前必须停掉界面进程**（`ScreenLink.exe` 一直占着 `ScreenLink.Windows.Core.dll`）→
  `Copy-Item` 静默失败 → 装上去的还是旧 dll。
* `cfgtool` 从脚本里跑**必须给 stdin**（`"" | MfTest.exe cfgtool ...`），
  否则它会等密码**挂住**（本次挂了一次，命令超时转后台）。
* 服务器重启后 **BoomingRouter 代理（127.0.0.1:10810）不会自动起来** →
  `git push` 会失败；**直连是通的**：`git -c http.proxy= -c https.proxy= push` ✓。

### 4.18 ⭐ 收工时的最终结论：配置被覆盖的**真凶**已用审计日志锁定

**审计日志（新增的诊断手段）**：每次配置写盘都记一行
`%ProgramData%\ScreenLink\logs\config-writes.log`：

```
2026-12-26 11:32:54.482 | proc=MfTest      | Fps=20 | Max=2880x1800 | Sharpen=0.5 | Q=12 | Source=display | Sec=2880x1800
2026-12-26 11:33:00.673 | proc=ScreenLink | Fps=60 | Max=2560x1440 | Sharpen=0.5 | Q=12 | Source=display | Sec=2880x1800
```

**读法**：第二行的写者是 **WPF 界面（`ScreenLink.exe`）**，
它把 `Fps` / `MaxWidth` / `MaxHeight` 写成了**自己启动时的旧控件值**（60 / 2560×1440），
而 `Sharpen` / `EncoderQuality` / `Sec` 是它**刚从磁盘读到**的（所以是对的）。
⇒ 「只坏一部分」的签名就是这么来的：**凡是界面控件里有对应项的字段都会被旧值盖回去**。

**为什么"界面发现磁盘变了就刷新控件"没拦住**：
界面的写入发生在**刷新之前** —— 触发它的是界面启动后的
「刷新显示器列表」那条自动路径（`SaveOptionsToDisk(Main_What_Display, announce:false)`），
而那条路径用的是**控件当时的值**。

**明天怎么修（三选一，按稳妥度排序）**：

1. ⭐ **`SaveOptionsToDisk` 加"只写显示字段"的模式**：
   刷新显示列表 / 切屏这类**自动路径**只写 `Source/DisplayIndex/DisplayName/DisplayId`，
   其余字段保持磁盘上的值 → 最小改动、最精准。
2. ⭐⭐ **基线比对**：界面保存时逐字段和"上次从磁盘加载的值"比，
   **只有用户真正改过的字段才写** → 最彻底，但要给每个字段记基线。
3. ⭐⭐⭐ **界面启动时不做那次自动保存**（延后到用户真的动过任何控件之后）→ 治标。

> ⭐ **验证方法（固定套路，明天照着跑）**：
> ```powershell
> # 保留审计日志！不要在写配置**之前**删它（我这次删早了，把关键证据删了）
> "" | MfTest.exe cfgtool --set Fps=20 --set MaxWidth=2880 --set MaxHeight=1800
> # 盯 60 秒：配置必须不变；再看 config-writes.log 里有没有界面写的行
> ```

#### ⚠️ 今晚修掉的**致命 bug**：`Load()` ↔ `TryUpdate()` 无限递归

我加的「配对凭据只合并这两个字段」用了 `TryUpdate`，而 `TryUpdate` 内部会再 `Load()`，
`Load()` 发现缺凭据又去写 → **无限递归 → 爆栈**。

**症状**：`%ProgramData%\ScreenLink\` 里只有 `config.lock`、**`screenlink.json` 永远建不出来**；
进程看起来"卡住不动"（我一度以为是 cfgtool 在等密码 ⭐ —— 其实是在爆栈）。

**修法**：`Load()` 的主体拆成 `LoadCore(bool allowPairingWriteBack)`：

* 公开 `Load()` → `LoadCore(true)`（缺凭据时合并写回，**但不递归**）；
* `TryUpdate()` 内部 → `LoadCore(false)`（**不回写** → 断掉递归）。

> ⚠️ 教训：**给"读"加写副作用**时，一定要想清楚重入路径 —— 读→写→读→写… 很容易成环。

### 4.19 🐛 2026-12-30：代理崩溃循环 + 副屏分辨率死循环（用户报「连接时反复弹提示」）

用户反馈：**"连接的时候总是会反复提示发现额外设备"**。
追下来是**两个独立的 bug 叠在一起**，都会让"每次连接"重来一遍：

#### 🐛 ① DXGI 守卫漏判虚拟屏 → **原生崩溃 → 代理每 10 秒重启一次**

**证据链**（Windows 事件日志 → 应用错误 id=1000）：

```
出错应用程序名称： ScreenLink.Agent.exe
出错模块名称： coreclr.dll
异常代码： 0xc0000005        ← 原生访问违例
错误偏移： 0x00000000001d45dc  ← 12-28 和今天两次完全一致
```

代理日志里连着三个不同的 PID：

```
[14:36:28] ScreenLink Agent 启动 (PID 10304, ...)
[14:36:41] ScreenLink Agent 启动 (PID 12916, ...)   ← 上一个崩了
[14:36:51] ScreenLink Agent 启动 (PID 15424, ...)
```

**根因**：`DxgiCapture.TryCreate` 里"本机有虚拟屏就整块不走 DXGI"的那个守卫

```csharp
// ❌ 旧代码
if (d.IsAttached && DisplayTopologyManager.IsVirtualDisplayDevice(d)) { return null; }
```

**`d.IsAttached` 是多余的**。虚拟屏当前**没接在桌面上**时（0×0 未连接）
`IsAttached` 就是 false → 守卫**不生效** → 照样在「挂着 IddCx 输出的那块适配器」
上建桌面复制 → **原生崩溃 0xC0000005**（.NET Core 抓不住 → 进程直接死）。

代理日志里那台机器的虚拟屏状态正好是这样：

```
[9] Virtual Display Driver (\\.\DISPLAY30) 0×0 @ (0,0) [未连接] id=Root\MttVDD
```

⇒ **修法**：`if (DisplayTopologyManager.IsVirtualDisplayDevice(d))` —— **去掉 `IsAttached`**。
本机只要**装了** IddCx 虚拟显示器（接不接在桌面上都一样）就整块不用 DXGI
（与 §4.10 的结论一致：GDI 在虚拟屏上实测反而更快）。

⚠️ 这也解释了 §4.10 里"崩的不只是虚拟屏自己、同一块适配器上的物理输出一样崩"：
守卫一旦漏判，DXGI 就会去复制 **DISPLAY1**（AMD 那块，虚拟屏也挂上面）→ 崩。

#### 🐛 ② 副屏分辨率"保持一致"同步 → **每 30 秒重启一次虚拟屏设备节点**

代理日志（循环非常规律）：

```
[14:36:52] 副屏分辨率：当前 0x0，与配置「2880x1800」不一致 → 重新应用
[14:36:52] 副屏分辨率：目标 2880×1800（配置「2880x1800」）
[14:36:52] 副屏分辨率：需要重启显示器才能生效（已重启虚拟屏设备）
[14:37:22] 副屏分辨率：当前 0x0，… → 重新应用        ← 又来一轮
```

**根因**（`AgentSecondaryDisplay.ApplySecondaryResolutionAsync`）：

```csharp
bool ok = VirtualDisplayController.TryApplyResolution(...);
if (!ok) return false;                 // ← 失败时**不记冷却时间**
_lastAppliedAt = DateTime.UtcNow;      // ← 只在成功时记
```

失败路径上 `TryApplyResolution` **已经把设备节点重启过了**（副作用已发生：
设备名变了、采集被打断、留下一堆僵尸显示节点），可 `_lastAppliedAt` 没记
→ 下次同步只要过 30 秒的 `_lastAutoSyncAt` 限速就又来一轮 → **死循环**。

实测后果：设备名从 `DISPLAY10` 一路涨到 **`DISPLAY30+`**（每次重启都留一个僵尸节点），
每次重启都把采集打断（日志「采集失败：没有新画面（设备被重置）」）。

**修法（两处）**：

1. **成功失败都要记 `_lastAppliedAt`**（冷却 120 秒，而不是 30 秒）；
2. **虚拟屏当前没接在桌面上（0×0 未连接）→ 本轮不折腾它**：
   一块没接桌面的屏根本不需要分辨率，而改分辨率要**重启设备节点** —— 纯副作用没有收益。
   等拓扑那边把它接上桌面（扩展模式）之后再同步才对；
3. 连续失败 3 次 → **暂停自动同步 10 分钟**（`_syncPauseUntil`），等人工干预。

#### 🐛 ③ 服务把代理拉起来后**没有退避**（次要）

`SessionAgentManager` 有 `delay = min(5 × 重启次数, 30)`，但**代理跑不到 1 分钟**
（崩溃循环里只活 1 秒）→ 计数永远清不掉 → 于是 5/10/15/20/25 秒一路重启。
DXGI 那个崩溃修掉之后这条就只是兜底了。

#### ⭐ 为什么用户的感受是「反复弹提示」

代理每重启一次 → **重新枚举 adb 设备 → 重新建 USB 隧道 → 重新握手**，
平板端每次都当成"又来了一台电脑"，Windows 端每次都重新检测设备、
托盘反复弹「链路已断开，正在重连…」⇒ 表现就是**连接时反复弹提示**。

> ⭐ **教训**：**"原生崩溃"这种连异常都抓不住的故障，症状会出现在完全无关的地方**
> （这里是"连接时反复弹提示"）。查这类问题先看**事件日志的应用错误 id=1000**，
> 比在业务日志里翻更省事。

### 4.20 🐛 2026-12-30 续：自适应缩放的锁漏了 + **部署必须拷 dll 不只拷 exe**

#### 🐛 ④ 自适应缩放的锁写在了「成功分支」里 → 流一直是 80%

**症状**：虚拟屏已经是 2880×1800、拓扑已经是 Extend（2 块屏），
可**推流还是 2304×1440**（= 2880×1800 的 80%）→ 清晰度白提。

**根因**：`runner.AdaptiveScaleEnabled = false`（"不许自适应缩放把分辨率降回去"）
写在 `ApplySecondaryResolutionAsync` 的**成功分支**里，
而"分辨率本来就对得上 / 虚拟屏还没接上桌面"时根本走不到那里 → **锁漏了**。

⇒ 改成**由配置驱动**：只要配置里写了副屏分辨率（`SecondaryResolution` 非空），
解析出目标分辨率后**立刻**锁住自适应缩放。

> 这条 AGENTS.md 第十节早就写过了（"锁要由**配置**驱动，不是'执行切换时才锁'"），
> 只是当时没落实到代码 —— **教训：写进文档的结论要回头核对代码**。

#### ⚠️⚠️ 部署坑：**代码在 .dll 里，不在 .exe 里**

`ScreenLink.Agent` 是**类库 + apphost** 结构：

```
ScreenLink.Agent.exe    ← 只是启动壳（apphost），几乎不变
ScreenLink.Agent.dll    ← ★真正的代码在这里★
```

⇒ **只拷 exe 等于没部署**（壳的哈希还是一致 → 看起来"部署成功"，
但跑的还是旧 dll → 改的东西一点没生效，还白等一轮验证）。

**必须拷的三个文件**（`C:\Program Files\ScreenLink\`）：

| 文件 | 内容 |
|---|---|
| `ScreenLink.Windows.Core.dll` | 共享库（采集/编码/协议/配置） |
| `ScreenLink.Agent.dll` | **代理的代码在这里** |
| `ScreenLink.Agent.exe` | apphost 启动壳 |

> ⚠️ 同理：**部署后要用"行为特征"验证，不能只看哈希** ——
> 哈希一致只说明"文件换过去了"，不说明"跑的是新代码"。
> 这次就是靠日志里出现新文案（"本轮不折腾它"）才发现没生效。

> ⚠️ `dotnet build`（不是 publish）产出的就是 `xxx.dll` + `xxx.exe` 两个文件；
> `ScreenLink.Windows` / `ScreenLink.Service` 大概率同理 —— **部署前先确认清楚**。

### 4.21 ✅ 界面覆盖用户配置：4.18 的方案②「基线比对」已实现（2026-12-30）

**做法的核心一句话**：
> **只写用户真正改过的字段** —— 控件值和「界面上次从磁盘读到的值（基线）」一样
> ⇒ 用户没动过 ⇒ **保留磁盘上现在的值**（可能是别的进程刚写进去的）。

```csharp
// 界面每次从磁盘刷新控件时记一份基线
_baseline = o;          // ApplyOptionsToUi 末尾

// 保存时逐字段比对
int fps = (int)Math.Round(FpsSlider.Value);
if (b != null && b.Fps != fps) o.Fps = fps;      // 用户没动过 → 不写（保留磁盘的值）
```

覆盖的字段：`Fps` / `Bitrate` / `TouchReturn` / `MaxWidth` / `MaxHeight` /
`Encoder` / `RateControl` / `LinkMode` / `WifiHost` / `Port` / `BroadcastMode` /
`SharedFolders` / `Source` + `DisplayIndex` + `DisplayName`。

⚠️ **为什么不用「只写显示字段」那种小修**：
「刷新显示器列表」那条自动路径（`SaveOptionsToDisk(Main_What_Display, announce:false)`）
会走**整个**保存函数 → 十几个字段全被控件的旧值盖回去。
只豁免显示字段解决不了 `Fps` / `MaxWidth` 这些 —— **基线比对才是对症的**。

⚠️ **验证套路（照着跑）**：

```powershell
# 1) 记下审计日志的当前行数（**不要删它**）
$a = "$env:ProgramData\ScreenLink\logs\config-writes.log"
# 2) 改配置
"" | MfTest.exe cfgtool --set Fps=20 --set MaxWidth=2880 --set MaxHeight=1800
# 3) 把界面开起来（ScreenLink.exe --tray），等 80 秒
# 4) 配置必须还是 Fps=20 / 2880×1800；审计日志里界面那一行的内容应与磁盘一致
```

> ⚠️ **别用 `Get-Content`/`Set-Content` 读写源码**（见血泪规则 1）；
> 读日志文件用 `[IO.File]::ReadAllText($p, [Text.Encoding]::UTF8)`，
> 而且**代理/服务正在写日志时要用共享读**（`FileShare.ReadWrite`），
> 否则会抛"文件正被另一进程使用"。

### 4.22 🐛 2026-12-30 续：平板端「自由小窗」退不出 → **反复弹提示 + 画面被缩小**

用户原话：**"连接的时候总是会反复提示发现额外设备"** + **"主机屏幕一缩"**。
到这一步才把最后这环对上 —— 提示在**平板上**，画面缩小也因为**同一个原因**。

#### 现象（平板端 logcat）

```
I/MainActivity: smallWindow check: container=3048 小窗=true     ← 一直是小窗
I/MainActivity: 已请求 MIUI 全屏模式 (requestFullscreenMode(1)) ← 调用成功了
I/MainActivity: API requestFullscreenMode(int, OutcomeReceiver)  ← API 确实存在
```

* 窗口 bounds 超出屏幕（left=558、right=3606，屏幕只有 3048 宽）——
  **MIUI 的「自由小窗」是系统级缩放**，应用视图仍是全屏尺寸，只是整个窗口被缩小显示。
* ⇒ 视频区只有 **3048×1628**（不是 3048×2032）→ **画面缩在中间 = 用户说的「主机屏幕一缩」**。

#### ⭐ 这台 ROM 上**没有任何编程退出的接口**（实测，别再试）

| API | 结果 |
|---|---|
| `Activity.setInFreeFormMode(boolean)` | **不存在**（HyperOS 去掉了） |
| `Activity.setInMultiWindowMode(boolean)` | **不存在** |
| `Activity.requestFullscreenMode(int, OutcomeReceiver)` | **调用成功但窗口纹丝不动** |

App 实际存在的相关 API（`logFullscreenApis()` 打出来的）：
`isInMultiWindowMode()` / `onMultiWindowModeChanged(boolean)` / `requestFullscreenMode(int, OutcomeReceiver)`。

⇒ **唯一的办法是用户在 MIUI「最近任务」里点「全屏」**。
（自由小窗通常是用户自己把窗口拖成小窗造成的 —— 系统日志里有
`MiuiDesktopModeController: fullScreenToFreeformOrToBack`。）

#### 🐛 真正让用户抓狂的是「反复弹提示」

`scheduleSmallWindowRetry()` 失败后**每次都弹一次 Toast**
（「无法自动退出小窗，请点最近任务里的『全屏』按钮」），
而 Windows 端**每次重连都会 `am start` 拉起 App** → 每拉起一次就弹一次
⇒ **"连接的时候总是会反复提示"** ✓

**修法**：

1. Toast **5 分钟内只弹一次**（`smallWindowToastShownAt`）；
   退出小窗成功后计数立刻清零；
2. `checkSmallWindow()` 的日志**只在状态变化时打**
   （这个函数每秒被调一次，原来每秒刷一行 → 日志被刷爆）；
3. ⚠️ **试过但**❌**的方案**：「重起一个新 task 退出自由小窗」
   （`FLAG_ACTIVITY_NEW_TASK | FLAG_ACTIVITY_CLEAR_TASK` + `finish()`）
   —— **会变成无限重起循环**（新 task 照样是自由小窗 → 又触发退出 → 又重起…），
   比原 bug 更糟。**别再试。**

#### 🐛 配套：Windows 端要能说清「为什么连不上」

平板端点了「完全退出」（或返回键按到底）→ 平板写 `quit.flag`
→ Windows 端代理**不再自动拉起它** → 用户在电脑上只看到"连不上"，完全不知道原因。

**修法**：代理把这个状态写进健康文件（`disconnectKind = "TabletQuit"`），
界面据此显示：

> **平板端已退出投屏 —— 请在平板上重新打开 ScreenLink App（或拔插一次 USB）**

（新增本地化 key `Main_Disconnect_TabletQuit`，中英文各一份。）

#### ⭐ 整条因果链（这一轮的"总账"）

```
Windows 端代理每 10 秒崩溃重启（DXGI 原生崩溃，4.19）
   └→ 每次重启都 am start 重新拉起平板 App
        └→ App 每次都进「退出自由小窗」的重试链
             └→ 失败就弹一次 Toast   ← 用户说的「反复提示」
                  └→ 且画面一直缩在小窗里  ← 用户说的「主机屏幕一缩」
```

⇒ **两边都修**：崩溃不再发生（4.19）+ Toast 不再刷屏（4.22）→ 现象消失。

### 4.23 🐛 2026-12-30 续：返回键把平板端「自杀」+ cfgtool 不用密码也能改配置

#### 🐛 返回键按到底 = 平板端自杀（投屏会话直接断掉）

**现象**：外面来一个 `adb shell input keyevent KEYCODE_BACK`（误触、系统手势、别的脚本）
→ 平板 App 的 `handleBack()` 走到最后一档 → 调 `doExit()` →
**写「用户手动退出」标记 + 停服务 + 关界面** →

* 平板不再监听 50000 → Windows 端连不上；
* 代理看到标记就**不再自动拉起 App** → 用户只看到"连不上"，完全不知道原因。

logcat 里的证据：

```
I/adbd: adbd service requested 'shell,v2,raw:input keyevent KEYCODE_BACK'
I/MainActivity: 用户请求完全退出
I/QuitMarker: 已标记「用户手动退出」
I/ScreenLinkService: 收到退出指令，停止服务
```

**修法**（语义分家）：

| 动作 | 语义 | 写标记？ | 停服务？ |
|---|---|---|---|
| **返回键**（按到底） | **收起界面** | ❌ | ❌（`closingByBack` 让 onDestroy 跳过 stopService） |
| 设置里的「完全退出」按钮 | 真的退出 | ✅ | ✅ |

⇒ 返回键误触只是收起界面，**投屏会话不断**；想真退出就点那个按钮。
（`onDestroy` 里加 `&& !closingByBack` 才不会停服务 —— 只改 `handleBack()` 是不够的。）

#### ⭐ `cfgtool` 不用密码也能读/写加密配置

**为什么需要**：设置锁启用后配置是加密的，`cfgtool` 原来只在"给了密码"时才继续，
否则直接退出 —— 于是**改配置必须去点界面**。

**关键**：生产代码里 `OptionsStore.Load()` / `TryReadConfigJson()` **本来就**会回退到
`ServiceKeyStore.TryLoadKey()`（`svc\key.dat`，**机器密钥**，拥有者能读）——
但**保存**路径 `TrySaveCore()` 只认**进程内的会话密钥**。

⇒ `cfgtool` 的修法：没给密码时，把机器密钥 `SetSessionKey()` 进去，然后照常走。

```csharp
byte[]? machineKey = null;
try { machineKey = ServiceKeyStore.TryLoadKey(); } catch { }
if (machineKey is not null && machineKey.Length > 0) {
    OptionsStore.SetSessionKey(machineKey);   // ← 没有这句就「跳过保存」
}
```

> ⚠️ `svc\key.dat` 的 ACL：**SYSTEM 完全控制 + 拥有者（登录用户）Modify**
> （AGENTS.md 4.5 说"只有 SYSTEM 能读"是**过时的** —— 实测拥有者能读，
> 这正是 cfgtool 能用机器密钥的原因）。

用法（**密码留空**即可，脚本里要记得给 stdin，否则它会等密码挂住）：

```powershell
"" | MfTest.exe cfgtool --show
"" | MfTest.exe cfgtool --set Fps=20 --set MaxWidth=2880 --set MaxHeight=1800
```

#### ⭐ 「退不出小窗」其实是**时机问题**，不是"MIUI 不给退"

4.22 里我判"这台 ROM 没有可用的编程退出接口" —— **那个结论要修正**：

* `requestFullscreenMode(1)` **调用成功但当时没生效**（App 刚起来，MIUI 还没稳）；
* 隔一会儿（onResume 的 `postDelayed(500 ms)` 那次）**再请求就成功了**：

```
APP: smallWindow check: container=3048 小窗=true
APP: 已请求 MIUI 全屏模式 (requestFullscreenMode(1))
...
APP: smallWindow check: container=3048 小窗=false     ← 退出来了
APP: upscale: container=3048x1695 rect=2724x1695 video=2880x1792 windowScale=1.0 → 0.9458
```

⇒ **结论**：退小窗是能退的，**只要重试得够久**（原来 3 次 × 600 ms ≈ 1.8 s，太短）。
现在有 `onResume` 的 500 ms 再来一次 + 每次进入小窗都重试 → 实际退得出来。

> ⚠️ 但**「重起新 task」那个方案仍然不能用**（会无限重起循环）—— 4.22 的结论不变。

**最终效果**（实测）：流 **2880×1792 @ 20fps**（静止时 5fps），
平板 `windowScale=1.0 → 0.9458`（**1:1 不放大**，字是锐的）。

### 4.24 ✅ v1.0.1 发布（2026-12-30）

* **tag** `v1.0.1` → commit `caed124`
* **GitHub Release**：https://github.com/fogyisland/ScreenLink/releases/tag/v1.0.1
* **资产**（10 个，每个包都带 `.sha256`）：
  `ScreenLink-1.0.1-win-x64.msi`（英文）、
  `ScreenLink-1.0.1-win-x64-zh-CN.msi`（中文）、
  `ScreenLink-1.0.1-android.apk`、
  两个 `.wixpdb`（MSI 调试符号）
* **校验和三方一致** ✅：本地 `Get-FileHash` = `.sha256` 文件 = 从 GitHub 下载回来的那份

**这一版的内容**（一整串互相叠加的 bug，见 4.19 / 4.20 / 4.22 / 4.23）：

| # | 修的东西 | 在哪 |
|---|---|---|
| ① | DXGI 守卫漏判虚拟屏 → 原生崩溃 0xC0000005 → 代理每 10 秒重启 | Core |
| ② | 副屏分辨率同步每 30 秒重启设备节点的死循环 | Agent |
| ③ | 自适应缩放的锁改成由配置驱动（流不再停在 80%） | Agent |
| ④ | 界面保存改成**基线比对**（只写用户真正改过的字段） | UI |
| ⑤ | 平板端退出小窗失败不再反复弹 Toast（5 分钟一次） | Android |
| ⑥ | 平板端**返回键**改成只收起界面，不再自杀 | Android |
| ⑦ | 界面明确提示「平板端已退出投屏」 | Core/Agent/UI |
| ⑧ | 安卓端版本号对齐到 1.0.1（versionCode 1→2） | Android |
| ⑨ | `cfgtool` 不用密码也能读写加密配置（走服务侧机器密钥） | MfTest |

**发布时的实测状态**：服务 Running · 代理 1 个 · 流 **2880×1792**（Fps=20，静止降到 5）
· 拓扑 Extend / 2 块屏 · 平板端 1:1 不放大（`windowScale 1.0 → 0.946`）· 崩溃 0 次。

> ⚠️ **发布前的清单**（照着做，别跳）：
> 1. `dotnet build`（改了 Core 一定要 `--no-incremental`）
> 2. `installer\build-msi.ps1`（含 `msiexec /a` 验证）
> 3. `D:\packageAPK\package-apk.ps1 -BuildType release`（**不要**带 `-Install` 就发版）
> 4. `git tag -a v1.0.1` + `git push origin v1.0.1`
> 5. `gh release create v1.0.1 --notes-file ... <资产>`
> 6. 校验和自检：本地 vs `.sha256` 文件 vs 从 GitHub 下载回来的那份，**三者一致**
>
> ⚠️ **安卓端版本号要跟着发布版本走**（`app/build.gradle.kts` 的 `versionCode` / `versionName`）——
>   以前一直写 1.0，发布出去的包却叫 1.0.1，平板上「关于」显示的版本对不上。
>   这两个值**不参与协议握手**（协议版本是 `Protocol.kt` 的 `PROTOCOL_VERSION = 2`），改它不影响连通性。

### 4.25 🔍 v1.0.1 发布后全面体检（2026-12-30 17:14–17:32）

**结论：核心链路全绿；揪出 1 条待查线索（返回键收起界面后帧冻结）。体检中途用户停掉服务，线索留到下次。**

#### ✅ 体检清单（全部实测，不是推断）

| 项 | 结果 |
|---|---|
| 服务 / 代理 / 界面 | Running / 代理 1 个（PID 34560，**16:43:45 起没重启过**）/ 界面 1 个 |
| 崩溃 | **0 次**（Id=1000）。16:28 那批 16 条 Id=1001 是 `LiveKernelEvent(WATCHDOG 显卡)` + `AppTermFailureEvent(带 atk.*)`，**与 ScreenLink 无关** |
| 流 | **2880×1792**，Link=True，Transport=usb，静止 5 fps |
| 副屏 | **DISPLAY97 稳定不再重启**（修复前 DISPLAY10→97 每 30 秒死循环）|
| 配置 | Fps=20 / 2880×1800 / Sharpen=0.5 / Q=12 / 16M / Source=display / DisplayId=Root\MttVDD ✓ |
| 界面不再偷写配置 | `config-writes.log` 最后一条 **16:42:19**，之后 0 次（基线比对生效）✓ |
| 平板端 | versionName=1.0.1(versionCode=2)、服务=1（**前台服务**）、quit.flag **不存在** |
| 返回键回归 | 按后：服务在、Link 不断、帧继续涨、不写标记 ✓ |
| CPU | 活跃 1.07 核；静止发帧 ≈0.8 核；（帧冻结后 0 核——见下面线索）|
| 外网 222.79.121.141:50000 | 16 条**全是历史 TIME_WAIT，45 秒 0 新增**；代码里只有 Loopback 与 LAN 发现会 Connect → 与当前会话无关 |
| 部署一致性 | 16:11 部署的 7 文件 vs 16:52 MSI 重编译**哈希不同但语义一致**（16:11 之后只改了 Android/MfTest/文档，Windows 运行时源码没动）|

#### ⚠️ 待查线索（下次第一件事）：返回键收起界面后，帧冻结

**现象链**（17:24 BACK → 17:29 起冻结）：

```
BACK → MainActivity finish（closingByBack，服务保持前台）
→ ~2 分钟后代理 FramesSent 冻结 11980、fps=0.0（采集 0.1ms = 循环根本没跑）
→ 平板 socket Recv-Q 堆 4 MB 不消费 → 画面必然冻在最后一帧
→ 但 Link=True、health 还在写、50000 两端 ESTABLISHED（假活）
```

**两个候选根因**：

* **A（平板侧）**：读取/解码协程挂在 **MainActivity 生命周期**上 → Activity finish 后没人读 socket → TCP 背压 → 代理 send 阻塞、整环停转。
* **B（代理侧）**：「静止降速」还有更深一级——静止 N 秒后**彻底停发**等输入唤醒（日志 `静止降速中 | 静止时 5 fps` 目标 5 实际 0.0，可疑）。

**鉴别实验（2 分钟）**：`adb shell am start -n com.screenlink.android/.MainActivity` 拉起界面 →

* 帧**立刻恢复** = A → 修法：读循环挪进 Service，或 BACK 只隐藏窗口不 finish；
* **不恢复** = B → 查 `LinkSessionRunner` 静止停发分支，确认是不是故意的。

> 修复前 BACK 是 `doExit()`（更糟：会话直接死 + 写标记连不上）；现在至少**会话活着、拉起 UI 即恢复**，属于"待优化"不是"致命"。

#### 🧰 体检方法坑（都是这次踩过的，省下次时间）

1. **quit.flag 判断**：`adb shell "ls xx 2>/dev/null"` 文件不存在时输出是**空串**，PowerShell 里 grep `No such` 永远匹配不上 → 误报"存在"。正确写法：
   `if [ -f <path> ]; then echo YES; else echo NO; fi`。
2. **进程 CPU**：服务子进程上 `OpenProcess/GetProcessTimes` 可能**拒绝访问**；最稳的是 `Win32_Process.KernelModeTime/UserModeTime` 两次采样差分（单位 100ns，÷10000=ms），不需要 Get-Counter。
3. **同源码两次构建哈希必然不同**（MVID/时间戳非确定性）→ 部署一致性看 **git 是否同提交**，别拿 SHA256 硬比对然后吓一跳。
4. **netstat 的 TIME_WAIT 行 PID 恒为 0（Idle）** → 无法归因；要么 grep 代码，要么**隔 45 秒抓两次看有没有新增**。
5. **体检直接读 `agent-health.txt`**：字段有 Stamp(unix ms)、FramesSent、Fps、Displays[]（DeviceName/DeviceString/Left/Top/Width/Height）、DisplayModes[]、DisconnectKind——比翻日志快得多。
6. **判断"是不是我们崩了"看 Id=1000 + 模块名**；Id=1001(WER) 里 `LiveKernelEvent`/`AppTermFailureEvent(atk.*)` 是显卡看门狗/华硕工具的事。
7. **代理日志在 `C:\ProgramData\ScreenLink\logs\agent-YYYYMMDD.log`**（按天滚动），健康文件同目录 `agent-health.txt`；PowerShell 控制台读会乱码，用文件工具读原文件。

### 5. 仍留着的

- 配对码 6 位 + 无 TLS（抓包可离线穷举）—— 架构级，见第六节。
- DXGI 在 IddCx 适配器上原生崩溃的**真正原因**不明；现在是整块适配器绕开（物理屏退回 GDI）。
- `System.gc()`（`ScreenLinkService.kt` OOM 分支）—— 看过上下文后**保留**：OOM 后主动回收是合理防御。
