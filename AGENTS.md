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
  在用户不知情时把服务拉起来（= 打开 0.0.0.0:5000）。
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

## 六、协议与关键实现备忘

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
    （已实测：`WifiHost=127.0.0.1:7000` + `adb forward tcp:7000 tcp:5000`
    → Agent 日志「开始推流（WiFi 127.0.0.1:7000）」）
- **端口常量只写一处**：`android/.../protocol/Ports.kt` 的 `ProtocolPorts.TCP`（5000）
  / `.DISCOVERY`（5001）。Android 端以前 `5000` 散在 4 个文件里
  （`ScreenLinkService.PORT` / `HostPort` 的兜底 / `HistoryEntry.display()` 默认参数 /
  `SessionSummary.address`），改端口漏一处 → 「连得上但界面显示另一个端口」。
  现在这些位置全部引 `ProtocolPorts`（`PortsTest.kt` 钉死数字）。
  ⚠️ 必须和 Windows 端 `ServiceOptions.WifiPort` / `.DiscoveryPort` 一致 —— 两端没有共享代码。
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
