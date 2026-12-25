# Windows 服务化架构说明

本文记录把 Windows 端改造成 **Windows 服务（非交互执行）** 时踩到的坑，
以及最终的架构与实测数据。

## 目标

- 开机自启，无需用户登录交互式 UI 就能工作；
- 不依赖「点开始投屏」这类手动操作；
- 采集、编码、推流全部在后台完成。

## 为什么不能「一个服务搞定」

Windows 服务运行在 **Session 0**（服务会话）。Session 0 与用户的交互式桌面之间
有硬隔离 —— 不是权限问题，是**窗口站（Window Station）** 不同。

实测（同一台机器、同一段代码，只改运行的会话）：

| 环境 | 进程窗口站 | `GetDC(NULL)` 抓屏幕 | `EnumWindows` |
|---|---|---|---|
| 交互式会话（Session 4，RDP） | `WinSta0` | ✅ 有内容 | ✅ 5 个窗口 |
| Session 0（SYSTEM，schtasks 触发） | `Service-0x0-3e7$` | ❌ 失败 | ❌ 0 个窗口 |

Session 0 里虚拟屏幕还会被降级成 `1024x768`。

枚举所有窗口站（`EnumWindowStations`）后可以看到 `WinSta0` 与
`Service-0x0-xxxx$` 是两个独立对象，`OpenWindowStation` 互相打不开
（err=5 `ACCESS_DENIED`）。安全桌面（锁屏 / 登录界面）所在的 `Winlogon`
窗口站根本不在枚举列表里 —— 从服务里抓登录界面是**不可行**的。

## 最终架构

```
ScreenLink.Service.exe   （Session 0，LocalSystem，常驻）
   ├─ 读配置 %ProgramData%\ScreenLink\screenlink.json
   ├─ 写日志 %ProgramData%\ScreenLink\logs\screenlink-YYYYMMDD.log
   ├─ 选目标会话（console / auto）
   └─ CreateProcessAsUser → ScreenLink.Agent.exe
                              （跑在目标会话里，SYSTEM 令牌，无界面）
                                 ├─ 采集 GDI / PrintWindow
                                 ├─ BGRA → NV12
                                 ├─ Media Foundation H.264 编码
                                 └─ adb forward → 平板 TCP 服务端
```

> 代理跑在**哪个会话**由 `AgentSession` 决定：
> `console`（默认）= 物理控制台会话（TigerVNC 式，投控制台画面），
> `auto` = 当前活动的交互式会话。

## 关键实现细节（都是踩坑得来的）

### 1. 选会话：不能只看控制台会话

`WTSGetActiveConsoleSessionId()` 返回的是**物理控制台**会话。
在 RDP 场景下它指向一个没人登录的会话（state=1 `WTSDisconnected`），
而真正的使用者在 RDP 会话里（state=0 `WTSActive`）。

正确做法：遍历所有会话，挑**能拿到用户令牌**的那个。

```csharp
WTSEnumerateSessionsW(IntPtr.Zero, 0, /*version=*/1, out info, out count);
```

> **签名陷阱**：`WTSEnumerateSessionsW` 有 5 个参数
> `(hServer, Reserved, Version, ppSessionInfo, pCount)`，
> **Version 必须为 1**，最后一个参数是**会话个数**而不是字节数。
> 写错会返回 `ERROR_INVALID_PARAMETER (87)` 且 count=0。

`WTS_SESSION_INFO` 的原生布局是 24 字节（含 4 字节对齐填充）。

### 2. `WTSGetActiveConsoleSessionId` 在 kernel32.dll

不在 `wtsapi32.dll` —— 放错 DLL 会报
`Unable to find an entry point named 'WTSGetActiveConsoleSessionId'`。

### 3. `lpDesktop` 必须留空！

这是最关键的一条。指定任何桌面名都会让 Agent 以
**`0xC0000142` (STATUS_DLL_INIT_FAILED)** 秒退，而且进程**连日志文件都建不出来**
（死在 .NET 宿主初始化之前）。

诊断矩阵（`ScreenLink.Service/LaunchDiagnostics.cs`，用 `cmd /c exit` 与真实 Agent 各测一遍）：

| 启动方式 | 退出码 |
|---|---|
| `lpDesktop = null` | **0x0 ✅** |
| `lpDesktop = "WinSta0\Default"` | 0xC0000142 ❌ |
| `lpDesktop = "RDP-Tcp#0\WinSta0\Default"` | 0xC0000142 ❌ |
| `lpDesktop = null` + `CREATE_NEW_CONSOLE` | 0x0 ✅ |

留空时系统会自动把进程放进**该会话自带的** `WinSta0\Default` —— 正是我们需要的。

### 4. 进程跟踪：不能用 `Process` 对象

`CreateProcessAsUser` 创建的进程不属于当前 `Process` 对象，
访问 `HasExited` 会抛
`Process was not started by this object, so requested information cannot be determined.`

正确做法：保存 `pi.hProcess` 句柄，用
`WaitForSingleObject(h, 0)` + `GetExitCodeProcess` 判断存活与退出码。

### 5. `CreateProcessWithTokenW` 在 advapi32.dll

不在 kernel32.dll。

### 6. 权限

服务以 **LocalSystem** 运行即可拿到 `SeTcbPrivilege` / `SeAssignPrimaryTokenPrivilege`，
`WTSQueryUserToken` 直接可用。普通用户账户则会拿到
`ERROR_NO_TOKEN (1008)`。

### 7. 代理必须自己切到「输入桌面」才能抓整个屏幕

这是最隐蔽、也最关键的一个坑。

服务用 `CreateProcessAsUser` 启动代理时，**代理线程继承的是服务进程所在的桌面**
（Session 0 的那个），而不是它自己所在会话的交互式桌面。后果：

* `EnumWindows` 照样能看到 5 个窗口 —— 很容易误判成"一切正常"；
* 但 `GetDC(NULL)` 拿到的不是真正的显示设备 DC → `BitBlt` 直接失败 →
  **抓不到整个屏幕**（`BitBlt` 返回 False，`GetLastError()` 还是 0）。

实测（`SCREENLINK_DIAG=1` 的诊断矩阵）：

```
lpDesktop = null                      → 正常启动 ✓
lpDesktop = "WinSta0\Default"         → 0xC0000142 ✗
lpDesktop = "RDP-Tcp#0\Default"       → 0xC0000142 ✗   （会话窗口站名确实是 RDP-Tcp#0）
lpDesktop = "Default"                 → 0xC0000142 ✗
```

**跨会话启动时，任何显式桌面名都会让进程 DLL 初始化失败**，
只有 `lpDesktop = null` 能启动（系统会自动分配会话的默认桌面）。

于是代理必须在启动时**自己纠正**：

```csharp
// 优先 OpenDesktop("Default")
// 失败就退一步用 OpenInputDesktop() —— 会话的输入桌面才是真正连着显示设备的那个
IntPtr h = OpenDesktop("Default", 0, false, DESKTOP_ALL);
if (h == IntPtr.Zero) h = OpenInputDesktop(0, false, DESKTOP_ALL);
SetThreadDesktop(h);
```

实测：`OpenDesktop` 返回 ACCESS_DENIED(5)，**`OpenInputDesktop` 成功**，
之后 `BitBlt` 返回 True，整个桌面正常抓取。

注意 `SetThreadDesktop` 要求该线程还没创建窗口/钩子，
所以要在 `Main` 的最开头调用；采集线程（线程池线程）也要各自切一次。

**验证方式**（代理启动时的自检）：

```
自检: GetDC(NULL) = 335618333
自检: BitBlt = True, err=0
自检: 左上角 64x64 平均亮度 = 229.0
自检: 屏幕抓取 OK（64×64, Y 平均 201.9）
```

## 触摸回传的前提:会话必须是「已连接」状态

触摸回传的协议链路是好的(事件能到 Windows 端、坐标映射也正确),
但最后一环注入鼠标会失败。三种原因(都会表现为 `SendInput` 返回 0):

| 原因 | 现象 | 处置 |
|---|---|---|
| 会话已断开 | `query session` 显示"已断开" | 客户端重连即恢复,服务不用重启 |
| 没有焦点窗口 | `GetForegroundWindow()` 返回 0 / Idle | 会话里需要有焦点的窗口 |
| UIPI | 注入方完整性级别低于目标窗口 | 注入方要用 SYSTEM 令牌 |

**RDP 会话一旦断开**,Windows 会把该会话的输入桌面切换到安全桌面
(`Winlogon`),此时普通进程的 `SendInput` / `SetCursorPos` 一律返回
`ERROR_ACCESS_DENIED (5)`。这是 Windows 的安全设计:
不然断开的会话就能被远程操控了。

参考(微软官方远程协助方案):

> "have your LocalSystem service start a helper in the console session with a
>  SYSTEM token. To do this, **set the session ID on a copy of the service token
>  with SetTokenInformation**, then call CreateProcessAsUser.
>  Before calling SendInput, the helper **attaches its thread to the current input
>  desktop with OpenInputDesktop and SetThreadDesktop**, and it does this again
>  **whenever the desktop changes**."

两条关键结论(都已落到代码里):

1. **注入线程必须挂在"当前输入桌面"上**(`OpenInputDesktop` + `SetThreadDesktop`),
   而且**桌面句柄会变**(RDP 重连时输入桌面会重建)——
   所以**不能缓存**,要定期重新 attach(实现里是每 500ms 一次)。
2. 安全桌面(`Winlogon`)的安全描述符**只放行 LocalSystem 等少数账户** ——
   所以代理最好用**服务的 SYSTEM 令牌**(改 SessionId)启动,而不是用户令牌。

Agent 的日志会明确写出来:

```
触摸注入失败(SendInput 返回 0),坐标=(377,123),累计 1 次。
SendInput 失败 err=5,会话4状态=已断开,切桌面=False(OpenInputDesktop 失败 err=5)
```

排查方法:

```powershell
query session      # 看目标会话的状态:活动/已连接/已断开
```

* **已连接 / 活动** → 触摸回传正常
* **已断开** → 触摸回传必然无效,等客户端连回来即可

另外,`SendInput` 失败时还有一条**不依赖输入队列**的兜底路径:
把鼠标消息直接发给指针下面的窗口(`PostMessage`),
远程控制类工具的经典做法,不受焦点/UIPI 影响。

## 两种采集模式

| 模式 | 配置 | 采集位置 | 适用 |
|---|---|---|---|
| **console**（默认，TigerVNC 式） | `AgentSession: "console"` | **物理控制台会话**（`WTSGetActiveConsoleSessionId()`） | 人不在工位、远程连进来时，投的是**工位上那块屏**，**不是远程桌面的内容** |
| auto | `AgentSession: "auto"` | 当前活动的交互式会话 | 想看"用户正在用的桌面"（远程时就是 RDP 会话） |
| **session0** | `Source: "session0"` | **Session 0 的 WinSta0\Default** | 以服务运行的程序（工控/HMI）。服务自己采集，不拉代理 |

> **为什么要 console 模式**：远程情况下 RDP / console 会话会被注销、被锁定，
> 靠"当前活动会话"不可靠。而**物理控制台会话**始终存在、并且绑定着物理显示器 ——
> 这正是 TigerVNC / RealVNC 服务模式的行为：
> 服务往控制台会话里拉一个采集进程，投的是控制台的画面。

### console 模式怎么把进程送进控制台会话

控制台会话**经常没有登录用户**（远程时控制台被注销/锁定），
`WTSQueryUserToken` 直接返回 `ERROR_NO_TOKEN (1008)`。
所以只能用**服务的 SYSTEM 令牌**改 SessionId 的官方方案：

```csharp
// 1) 复制服务自己的令牌
DuplicateTokenEx(systemToken, MAXIMUM_ALLOWED, ..., TokenPrimary, out sessionToken);
// 2) 改会话 ID
SetTokenInformation(sessionToken, TokenSessionId /* =12 */, ref sessionId, sizeof(int));
// 3) 用它启动采集进程
CreateProcessAsUser(sessionToken, null, cmdLine, ..., ref si, out pi);
```

实测（SYSTEM，目标是控制台会话 1）：

```
在会话 1 中启动 Agent（用户: 控制台会话）
会话 1 没有登录用户（WTSQueryUserToken err=1008），尝试用 SYSTEM 令牌启动
使用 SYSTEM 令牌（会话内）启动代理，以获得输入注入权限
Agent 已启动，PID=4828     ← 进程实际落在 Session 1
```

验证（`MfTest token` 探针，用改过 SessionId 的令牌起一个进程）：

```
该进程实际所在会话 = 1（目标 1）   ← 令牌改会话 ID 这条路是通的
```

### ⚠️ 三个把这条路径整个废掉的 Win32 坑

**① `SetTokenInformation` 的信息类必须是 12，不是 14**

```
TokenInformationClass:
  TokenSessionId      = 12   ← 对的
  TokenSessionReference= 14   ← 传整数会直接 ERROR_INVALID_PARAMETER(87)
```

写错的表现极具误导性：**令牌改会话 ID 一直失败，但错误信息是"参数无效"**，
看起来像"权限不够"，实际上是选错了枚举值。

**② `AdjustTokenPrivileges` 的 `TOKEN_PRIVILEGES` 布局，内核和文档不一致**

`GetTokenInformation(TokenPrivileges)` 返回的缓冲区是
`{ DWORD count; LUID_AND_ATTRIBUTES priv[] }` —— **没有 `Control` 字段**
（本机实测：28 个权限 → 340 字节 = `4 + 28×12`）。

而 `AdjustTokenPrivileges` 的**输入**结构，文档写的是
`{ DWORD count; DWORD control; LUID_AND_ATTRIBUTES priv[] }`（数组在偏移 8）。
本机内核实际按**偏移 4** 解析 —— 用文档的布局传过去，内核读到的 LUID 是
`{0,0}`（其实是我们的 `Control` 字段），于是**每一个权限都返回 1300
(`ERROR_NOT_ALL_ASSIGNED`)**，看起来就像"SYSTEM 令牌里没有 SeDebugPrivilege"。

代码里两种布局都试一遍，用返回码判断：

```csharp
if (TryAdjustPrivileges(token, luid, withControl: true))  return true;  // 文档布局
if (TryAdjustPrivileges(token, luid, withControl: false)) return true;  // 实际布局
```

**③ `LookupPrivilegeName` 的 LUID 参数是指针，必须 `ref`**

```csharp
[DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
static extern bool LookupPrivilegeName(string? sys, ref LUID luid, StringBuilder name, ref int len);
//                                            ^^^^ 按值传 → 被调方解引用野指针 → 访问冲突(0xC0000005)
```

按值传会直接让服务进程**访问冲突崩溃**（而且 `catch (Exception)` 抓不住）。

### session0 模式的两个硬性前提

1. **目标程序必须自己切到 `WinSta0\Default`**。
   服务默认跑在非交互窗口站 `Service-0x0-3e7$`，
   它的窗口在那个站上，从 `WinSta0\Default` **看不到**。
   参考实现见 `ScreenLink.Service/DemoWindow.cs`：

   ```csharp
   OpenWindowStation("WinSta0", 0, MAXIMUM_ALLOWED);   // 注意：第二个参数是 dwFlags，必须 0
   SetProcessWindowStation(hWinSta);
   OpenDesktop("Default", 0, false, MAXIMUM_ALLOWED);
   SetThreadDesktop(hDesk);
   ```

   **每个要创建窗口的线程都要切一次**（实测：新线程虽然继承窗口站，
   但桌面的继承不可靠 —— 主线程切好后，新线程创建的窗口在枚举里看不到）。

2. **目标程序把 HWND 告诉采集端**最可靠
   （跨线程 `EnumWindows` 在 Session 0 里不一定能枚举到）。
   `DemoWindow.OnCreated` 就是这么做的。

### Session 0 的固有限制

* 虚拟桌面分辨率被限制为 **1024×768**（没有物理显示器输出）；
* 没有 DWM → **DXGI Desktop Duplication 直接失效**，只能用 GDI
  （`GetDC(NULL)`+`BitBlt` 抓桌面 / `PrintWindow` 抓窗口）；
* 硬件编码器在 Session 0 里可能被驱动限制 → 用软编码
  （本项目用的就是 MS 软件 H.264 编码器）。

## 「把程序模拟成显示器」

这台机器的 USB-C 口是 **DP Alt Mode 输出**。`EnumDisplayDevices` 能看到这些
输出，但没接显示器时分辨率是 **0×0**：

```
[0] Intel(R) Graphics (\\.\DISPLAY1) 1920x1080 @ (0,0) [主]     ← 内屏
[1] Intel(R) Graphics (\\.\DISPLAY2) 0x0 @ (0,0) [未连接]        ← USB-C / DP 输出
[2] Intel(R) Graphics (\\.\DISPLAY3) 0x0 @ (0,0) [未连接]        ← DP 输出
```

0×0 的输出 **Windows 不会往上面画东西** —— 控制台会话就没有可采集的渲染目标。
要让"控制台画面"能被投出去，得给会话一个**真实存在**的显示目标：

| 方案 | 做法 | 代价 |
|---|---|---|
| **A. 真实显示器** | 在 USB-C 口插一个 USB-C/DP 显示器 → `DISPLAY2` 立刻有分辨率 | 要一块屏，但零开发量 |
| **B. 虚拟显示器（软件模拟一块屏）** | 装 IddCx 间接显示驱动，凭空造一块屏出来 | 需要 WDK 编译 + 驱动签名 |
| **C. 复用 Windows 自带的虚拟屏** | RDP 会话里已经有 `Microsoft Remote Display Adapter`（`RdpIdd_IndirectDisplay.sys`），实测 2880×1800 | 只在 RDP 会话里能用，控制台会话没有 |

方案 B 需要的驱动是标准做法（微软 `IddSampleDriver` / `spacedesk` 等），
**但必须签名**（正式签名要走微软硬件开发中心，测试签名要开 `bcdedit /set testsigning on`
并且重启）。这不是能在应用层绕过去的事。

代码侧已经准备好的部分：

* `ScreenCapture.ListDisplays()` —— 枚举当前会话的显示设备
  （`EnumDisplayDevices` + `EnumDisplaySettings`），代理启动时会打印；
* `Source: "display"` + `DisplayName` / `DisplayIndex` —— **锁定某一块屏**采集，
  虚拟显示器装好后直接按名字选它；
* `tools/install-virtual-display.ps1` —— 枚举现有虚拟显示器、安装驱动包、验证结果。

> 顺带一提：IddCx 显示器**不能用 `ChangeDisplaySettingsEx` 点亮**
> （实测返回 `DISP_CHANGE_FAILED`），必须走 `QueryDisplayConfig` /
> `SetDisplayConfig` 这套新接口。

## TigerVNC 的实现机制（对照参考）

代码在 `TigerVNC/tigervnc` 的 `win/` 目录下。下面是它的完整思路，
以及我们**照抄**和**故意不同**的地方。

### 1. 两个进程：服务只管"看门"，服务器才是干活的那个

| 进程 | 位置 | 职责 |
|---|---|---|
| `VNCServerService` | Session 0（SCM 服务） | 每秒检查控制台会话 id；变了就通知服务器进程退出；然后在**新控制台会话**里重启它 |
| `winvnc.exe -service_run` | 控制台会话 | 真正的 VNC 服务器：监听端口、抓屏、注入输入 |

关键代码（`win/winvnc/VNCServerService.cxx`）：

```cpp
case WAIT_TIMEOUT:
{
    ConsoleSessionId dwSessionId;              // = WTSGetActiveConsoleSessionId()
    if (OlddwSessionId.id != dwSessionId.id) {
        OlddwSessionId.id = dwSessionId.id;
        SetEvent(sessionEvent);                // ← 会话变了，通知服务器进程退出
    }
    DWORD dwExitCode = 0;
    if (hProcess == nullptr ||
        (GetExitCodeProcess(hProcess, &dwExitCode) &&
         dwExitCode != STILL_ACTIVE && CloseHandle(hProcess)))
    {
        hProcess = LaunchProcessWin(dwSessionId.id);   // ← 在新控制台会话里重启
    }
}
```

**这就是"TigerVNC 不显示远程桌面内容"的全部秘密**：
它永远把服务器进程放在**物理控制台会话**里，从不放到 RDP 会话。

### 2. 进入控制台会话的办法：偷 winlogon.exe 的令牌 ⭐

这是 TigerVNC 最值得抄的地方：

```cpp
DWORD GetLogonPid(DWORD dwSessionId) {
    // 遍历所有进程，找 winlogon.exe 里 SessionId == dwSessionId 的那个
    hSnap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    ... ProcessIdToSessionId(procEntry.th32ProcessID, &dwLogonSessionId) == dwSessionId
}

BOOL GetSessionUserTokenWin(OUT LPHANDLE lphUserToken) {
    ConsoleSessionId ID_session;                       // WTSGetActiveConsoleSessionId()
    DWORD Id = GetLogonPid(ID_session.id);
    OpenProcess(PROCESS_ALL_ACCESS, FALSE, Id);        // 打开 winlogon.exe
    OpenProcessToken(hProcess, TOKEN_ALL_ACCESS, lphUserToken);   // 拿它的令牌
}

HANDLE LaunchProcessWin(DWORD) {
    CreateProcessAsUser(hToken, nullptr, "\"winvnc.exe\" -noconsole -service_run",
                        nullptr, nullptr, FALSE, DETACHED_PROCESS, ...);
}
```

**为什么这个办法比我们的原方案好**：

* 每个会话都有一个 `winlogon.exe`（包括**没人登录**的控制台会话），
  所以不依赖 `WTSQueryUserToken`（它在会话无人登录时返回 1008）；
* winlogon 的令牌**天然就在目标会话里**，不用改 `TokenSessionId`
  → **不需要 `SeDebugPrivilege`**；
* 它是 SYSTEM 身份 → 注入输入不受 UIPI / 安全桌面限制。

我们原来"复制服务令牌 + `SetTokenInformation(TokenSessionId)`"那条路，
踩了三个坑（`TokenSessionId` 枚举值、`TOKEN_PRIVILEGES` 布局、
`LookupPrivilegeName` 的指针语义）—— 换成 winlogon 令牌后**三个坑全部绕过**。

> 现在我们的启动顺序是：
> **① winlogon 令牌（TigerVNC 方式，首选）→ ② 复制服务令牌改 SessionId → ③ 用户令牌**。

### 3. 采集：`DeviceFrameBuffer` 用 DIB section

`win/rfb_win32/DeviceFrameBuffer.cxx`：

```cpp
void DeviceFrameBuffer::grabRect(const Rect &rect) {
  BitmapDC tmpDC(device, bitmap);
  ::BitBlt(tmpDC, rect.tl.x, rect.tl.y, rect.width(), rect.height(),
           device, src.x, src.y,
           useCaptureBlt ? (CAPTUREBLT | SRCCOPY) : SRCCOPY);
}
```

* 底层是 **DIB section**（`DIBSectionBuffer`）—— `BitBlt` 直接写进自己的像素内存，
  **不需要 `GetDIBits` 再拷一次**；
* `CAPTUREBLT (0x40000000)` —— 包含**分层/半透明窗口**（我们早就用了 ✓）；
* 像素格式跟随设备（`DeviceContext::getPF(device)`）；
* 还有个 `UseCaptureBlt` 参数：默认**开**（慢一点，但保证 alpha 混合窗口正确）。

**我们已照抄**：采集缓冲改成 `CreateDIBSection`，`BitBlt` 直接落在我们的内存上，
省掉每帧一次 DDB→DIB 转换拷贝（2048×1216×4 = 10 MB/帧，30 fps ≈ 300 MB/s）。

### 4. 输入注入：`SInput.cxx`

* **鼠标**：主显示器内用 `mouse_event`（坐标按主屏归一化到 0..65535），
  主屏外用 `SendInput` + `MOUSEEVENTF_VIRTUALDESK`（虚拟桌面坐标）；
* **键盘**：keysym → `VkKeyScan()`（**依赖当前键盘布局**）→ `keybd_event(vk, MapVirtualKey(vk,0), flags, 0)`；
  或者 `RawKeyboard` 模式直接发扫描码（`KEYEVENTF_SCANCODE`）；
* 修饰键用 RAII 的 `KeyStateModifier` 管理（按下前查 `GetAsyncKeyState`，析构时还原）；
* `Ctrl+Alt+Del` 有专门的 `emulateCtrlAltDel()`。

**我们故意不同**：

| | TigerVNC | 我们 | 原因 |
|---|---|---|---|
| 键盘字符 | `VkKeyScan`（依赖键盘布局） | `KEYEVENTF_UNICODE` 直接注入字符 | 不受布局影响，中文/符号都能正确输入 |
| 鼠标坐标 | 主屏用 `mouse_event`，主屏外才 `SendInput` | 一律 `SendInput` + `MOUSEEVENTF_VIRTUALDESK` | 少一个分支，多屏坐标一致 |
| 增量更新 | `SetWinEventHook` 钩窗口事件 | 全帧重抓 | 我们的传输是视频流，全帧更简单 |

### 5. 我们**已经**抄了的两件事（2026-12-02 补齐）

早期这一节写的是"还没抄的两件事"，现在**两项都已实现**（详见下面
[「补齐的两件事（2026-12-02）」](#补齐的两件事2026-12-02)）：

| 特性 | TigerVNC | 我们的现状 |
|---|---|---|
| `Ctrl+Alt+Del` 注入 | `emulateCtrlAltDel()` | ✅ 已实现：协议 `CtrlAltDel(0x1B)` → 代理 `LinkSessionRunner.OnCtrlAltDel()`（`LinkSessionRunner.cs:2606`）→ `sas.dll!SendSAS`；代理发不出去时写请求文件，由服务在 Session 0 用 `SendSAS(FALSE)` 发到物理控制台会话（`ScreenLinkWorker.cs:151`）。**故意不用拼按键** —— SAS 被内核过滤器拦着，`SendInput` 拼出来的进不去 |
| 会话变化自动跟随 | 每秒比对控制台会话 id，变了就重启服务器进程 | ✅ 已实现：`SessionAgentManager.CheckConsoleSessionChanged()`（`SessionAgentManager.cs:303`）。**轮询周期是 1 秒**（`ScreenLinkWorker.cs:196`：`await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken)`，与 TigerVNC 一致），而且控制台会话是**按窗口站名识别**的（`TryGetRealConsoleSession()`，`SessionAgentManager.cs:1664`/`1684`：窗口站名恒为 `Console`），不是直接用会抖动的 `WTSGetActiveConsoleSessionId()`；另外搬家前还要求新会话号**连续稳定 5 秒**才认账（`consoleStableMs = 5000`，`SessionAgentManager.cs:326`） |

> 补充：`WTSGetActiveConsoleSessionId()` 在 RDP 连入时会在多个会话号之间来回跳
> （实测 2.5 小时跳 7 次），所以改成"按窗口站名找物理控制台"才是根本解，
> 5 秒去抖是双保险。详见下面 ② 与 ②.4。

## 补齐的两件事（2026-12-02）

### ① Ctrl+Alt+Del（协议 0x1B）

按 TigerVNC 的路子实现，但用 `sas.dll!SendSAS` 而不是拼按键：

```
平板按钮 → 协议 0x1B → 代理
   ├─ SendSAS(TRUE)  → SAS 送到本会话的当前桌面（锁屏时是安全桌面）
   └─ 失败(err=1753 控制台没登录用户) → 写请求文件
                                    → 服务(Session 0, SYSTEM) SendSAS(FALSE)
                                    → SAS 送到物理控制台会话 ✅
```

实测日志：

```
收到 Ctrl+Alt+Del 请求
Ctrl+Alt+Del（本会话）: SendSAS 失败 err=1753
已转交服务，由 Session 0 向物理控制台会话发送 Ctrl+Alt+Del
Ctrl+Alt+Del（控制台会话）: SendSAS(FALSE=控制台会话) 已发送
```

`SendSAS(FALSE)` **只允许 Session 0 的 SYSTEM 进程调用**，
所以这一步必须由服务来做 —— 这也是为什么我们需要一个常驻的服务进程。

### ② 控制台会话变化自动跟随（TigerVNC 式）

TigerVNC 的服务每秒比对 `WTSGetActiveConsoleSessionId()`，
控制台会话一变就把服务器进程搬过去。我们现在也这么做：

```csharp
uint console = WTSGetActiveConsoleSessionId();
if ((int)console != _currentSessionId) {
    _log($"物理控制台会话从 {_currentSessionId} 变成了 {console}，把代理搬过去");
    StopAgent();
    _currentSessionId = 0;   // 下一轮在新的控制台会话里重新拉起
}
```

服务主循环也改成 **1 秒一轮**（TigerVNC 就是 1 秒），
会话目录仍然 5 秒写一次（避免每秒写文件）。

#### ⚠️ 但这段代码直接抄过来会"用一会儿就断一次"（2026-12-02 修复）

**症状**：连上后投屏一切正常，但**过一段时间就断一次**，
平板上 fps 变 0、画面卡住，要等代理重启 + 重新建隧道才恢复。

**原因**：`WTSGetActiveConsoleSessionId()` 在**远程桌面连入时不稳定**。
它在多个会话号之间来回跳 —— 实测 2.5 小时内跳了 7 次：

```
13:48:46 物理控制台会话从 1 变成了 2，把代理搬过去
14:31:03 物理控制台会话从 2 变成了 1，把代理搬过去
14:35:35 物理控制台会话从 1 变成了 3，把代理搬过去
14:52:24 物理控制台会话从 3 变成了 1，把代理搬过去
15:10:04 物理控制台会话从 1 变成了 2，把代理搬过去
15:23:42 物理控制台会话从 2 变成了 1，把代理搬过去
16:06:04 物理控制台会话从 1 变成了 3，把代理搬过去
```

**每一次跳动都会 `StopAgent()`** → 杀掉代理进程 → **TCP 链路当场断掉** →
平板端只能等代理重启 + 重新 `adb forward` 才能恢复。

而且被搬去的会话可能是 **RDP 会话**（如 15:23 那次搬到了会话 1，
而会话 1 是 `rdp-tcp#0`）—— 画面会变成远程桌面的内容，
正好违反"绝不锁到远程桌面"的需求。

**修法一：按窗口站名找物理控制台（根本解）**

窗口站名是**稳定**的：物理控制台恒为 `Console`，
RDP 会话恒为 `rdp-tcp#N`。所以不用那个会抖动的 API，改成枚举会话找名字：

```csharp
// 物理控制台：窗口站名恒为 "Console"（RDP 会话是 "rdp-tcp#N"）
if (winsta.Equals("Console", StringComparison.OrdinalIgnoreCase)) { ... }
```

`TryGetRealConsoleSession()` 实现了这个；找不到才退回旧 API。

**修法二：搬家前去抖（双保险）**

即使 API 稳定，也要求**新会话号连续稳定 5 秒**才认账：

```csharp
const int consoleStableMs = 5000;
if (_pendingConsoleSession != (int)console) {
    _pendingConsoleSession = (int)console;      // 候选变了 → 重新计时
    _pendingConsoleSince = DateTime.UtcNow;
    return;
}
if ((DateTime.UtcNow - _pendingConsoleSince.Value).TotalMilliseconds < consoleStableMs) return;
```

真·会话切换（用户注销/登录）会持续稳定几秒以上，照样能跟上；
瞬时抖动会被这个窗口滤掉。

### ②.1 僵尸 adb forward 会越攒越多（2026-12-02 修复）

每次代理重启都会 `adb forward tcp:0 tcp:50000` 建一条新转发，
而旧的**只在代理正常退出时**才会删。代理被服务强杀（会话切换、崩溃）时，
转发就留下了 —— `adb forward --list` 里能看到一堆僵尸：

```
30481af8 tcp:57434 tcp:5000
30481af8 tcp:57543 tcp:5000
30481af8 tcp:57765 tcp:5000
30481af8 tcp:58247 tcp:5000
```

端口号越堆越多，最终 adb 分配不到端口 → **整条链路再也建不起来**。

**修法**：建新转发前，先把该设备上指向同一设备端口的旧转发清掉：

```csharp
await RemoveStaleForwardsAsync(serial, devicePort);   // 只删同 serial + 同 remote 的
```

### ②.2 Agent 连续崩溃后不再重启 = 投屏永远起不来（2026-12-02 修复）

原来连续崩溃 5 次就"放弃自动重启"。但这等于**永久死掉** ——
平板端只能一直显示 fps=0，除非手动重启服务。

**修法**：改成"冷却 30 秒后继续尝试"，而不是彻底放弃：

```csharp
_log($"Agent 连续退出 {_restartCount} 次，冷却 30 秒后继续尝试");
_nextStartAt = DateTime.UtcNow.AddSeconds(30);
_restartCount = 0;
```

### ②.3 投屏一段时间后断链、平板 fps 变 0（2026-12-02 修复）⭐

**症状**：投着投着，平板画面冻结在某一刻，状态栏显示 `0 fps / 延迟冻结在某个值`，
Windows 侧日志里「平板: 0 fps」一直刷，**链路却是通的**（RTT 正常，Ping/Pong 正常）。

**关键指纹**（按这个顺序查就能定位）：

| 现象 | 含义 |
|---|---|
| 平板 `0 fps` + 延迟值**冻结** | 平板端没收到新帧（不是解码慢） |
| MediaCodec `Qin:0, Render:0, Drop:0` | 解码器活着，但**一个输入都没收到** |
| SurfaceFlinger `frame=` 停在某个数 | 平板确实没渲染新帧 |
| Windows 侧「已发送 N 帧」**不再增长** | **Windows 端停发了** —— 根因在这边 |
| Windows 侧「采集 0.3 ms」（而不是几十毫秒） | 采集函数**立刻失败返回**，没干活 |

最后一条是决定性的：正常采集要 40~70ms，0.3ms 意味着 `CaptureWindow` 立刻返回 null。

#### 根因：采集目标切到了「Windows 登录」窗口，而那个窗口抓不到画面

日志里时间点完全吻合：

```
[16:54:50] 屏幕采集返回全黑（多半是远程桌面会话限制），自动改为抓取前台窗口
[16:54:50] 采集目标改为: Windows 登录 (1920×1080)   ← 切到了 LogonUI 的窗口
[16:54:51] 平板: 4 fps
[16:54:52] 平板: 0 fps        ← 从此永远 0 fps，「已发送帧数」冻在 12487
```

物理控制台会话没人登录时，屏幕上画的是 **LogonUI 的登录界面**。
那个窗口**不在我们采集线程所在的桌面上**（它在 Winlogon 的安全桌面里），
`PrintWindow` 只能抓到黑屏，`GetClientRect` 甚至直接失败 → 返回 null。

于是：

```
采集失败 → nv12 == null → 一帧都发不出去 → 平板解码器收不到任何输入
         → Render:0、fps:0、画面永久冻结
```

而**切过去就没有退路**了 —— 代码里没有任何"窗口抓不到就退回屏幕"的逻辑，
所以一帧都发不出去的状态会一直持续下去（实测持续了 40 多分钟，
直到重装服务才恢复）。

#### 为什么会误判成"屏幕抓不到"？

触发切换的是这个启发式：

```csharp
if (ScreenCapture.IsBlank(nv12) && !Win32.IsSecureDesktop()) { /* 退回抓窗口 */ }
```

`Win32.IsSecureDesktop()` 当时**判错了**。老实现是"当前线程的桌面句柄
≠ `OpenDesktop("Default")` 的句柄"，有两个毛病：

1. 依赖**调用线程**在哪个桌面上 —— 状态上报线程和采集线程可能不在同一个桌面；
2. `OpenDesktop("Default", ..., DESKTOP_READOBJECTS)` 在 SYSTEM 令牌下经常
   `ACCESS_DENIED`，打不开就直接"当成不是安全桌面"。

于是明明停在登录界面，却被判成"正常桌面" → 走进退回抓窗口的分支 → 切到 LogonUI → 死。

#### 修复（Windows 侧，四道防线）

1. **`IsSecureDesktop()` 改成看输入桌面的名字**：

   ```csharp
   IntPtr h = OpenInputDesktop(0, false, access);
   string name = GetUserObjectName(h);       // "Default" 或 "Winlogon"
   return !name.Equals("Default", StringComparison.OrdinalIgnoreCase);
   ```

   与调用线程无关，也不需要 `OpenDesktop("Default")` 的权限。
   实测：RDP 会话里是 `Default`，物理控制台停在登录界面时是 `Winlogon` → 判对。

2. **绝不把采集目标切到登录界面窗口**：

   ```csharp
   if (pick is not null && ScreenCapture.IsLogonWindow(pick)) { pick = null; }
   ```

   `IsLogonWindow` 先看标题（"Windows 登录" / "Windows 安全" / "Windows Hello"），
   再看**进程名**（`LogonUI.exe` / `CredentialUIBroker.exe`）—— 进程名最可靠。

3. **窗口采集失败/连续全黑 → 自动退回屏幕采集**（补上"退路"）：

   ```csharp
   if (nv12 is null || w <= 0 || h <= 0) { _windowFailCount++; ... }   // 连续 3 次 → 退回屏幕
   else if (ScreenCapture.IsBlank(nv12))  { _windowBlankCount++; ... } // 连续 30 帧 → 退回屏幕
   ```

4. **切换加 10 秒冷却**，防止"屏幕黑 → 切窗口 → 窗口也黑 → 切回屏幕 → …"的抖动死循环
   （每次切换都要重建编码器，平板端也要重建解码器，画面会不停闪）。
   抓不到画面的窗口还会被记进**黑名单**，冷却一过也不会再去试它 ——
   否则每 10 秒就重试一次，画面会周期性地卡一下。

5. **看门狗**：采集正常但 5 秒没发出任何画面 → 重建编码器（MF 编码器偶尔会卡住）。

#### 顺带修掉的两个"假数据"陷阱

* **`MeasuredFps` 是陈旧值**：它原来在 `AddFrameSample` 里顺手赋值 ——
  一旦停发帧就再也没人更新，值会**永远冻结在最后一帧的数值上**。
  实测日志里明明写着 `18.0 fps`，实际一帧都发不出去，排查时被带偏了很久。
  现在改成按时间窗**实时计算**的属性。
  （注意时间基准必须统一：帧率窗口用 `Stopwatch.GetTimestamp()`，
  不能用推流循环自己的 `sw.ElapsedTicks`，否则会把所有采样点判成过期。）

* **`IsOnSecureDesktop()` 靠窗口标题猜**：任何标题里带"登录"的应用窗口
  （很多国产软件的登录框）都会被误判成安全桌面 → 状态在"正常桌面/登录界面"
  之间反复乱翻。现在改成看**前台窗口的进程名**（`logonui` / `credentialuibroker`）。

#### 修复后（Android 侧）的加固

* **解码器看门狗**：喂了帧但 3 秒内一个输出都没有 → 重建 MediaCodec。
* **解码线程卡死检测**：单独的看门狗线程发现解码线程长时间没进展
  （多半是 `releaseOutputBuffer(index, true)` 在 BufferQueue 满时阻塞）→
  报给上层 → **整个重建解码器**（卡住的线程没法自己恢复，也不敢从别的线程动它的 MediaCodec）。
* **丢帧逻辑自愈**：连续丢帧超过 10 帧就改为照常显示 ——
  宁可画面旧一点，也不能没有画面（否则就是"一帧都不显示"的另一种冻结）。
* **`pendingFrames` 改成计数器**：原来用"时间戳队列长度"，而队列被限制成最多 16 个元素 ——
  真的积压超过 16 帧时读数被卡在 16（Windows 端以为严重积压 → 一直放慢），
  解码器重建时又被清零（Windows 端以为你饿着了 → 猛发）。两头都不准。

#### 怎么复现/验证这个 bug（已内置开关）

物理控制台停在登录界面时，"屏幕采集返回全黑"这个条件不容易自然出现，
所以加了两个**开关式调试 flag**（文件存在 = 开，删掉 = 关）：

```
%ProgramData%\ScreenLink\simulate-blank.flag       → 假装屏幕采集返回全黑
%ProgramData%\ScreenLink\simulate-nonsecure.flag   → 假装不在安全桌面上
```

两个一起放上，就复现了 16:54:50 的完整触发条件。**预期结果**：

* 日志出现一次「当前是 Windows 登录界面窗口（画在安全桌面上，抓不到），不切换采集目标」；
* **平板画面继续流畅**（18 fps），「已发送帧数」持续增长 —— 不再冻结。

实测（2026-12-02 18:06）：

```
[18:06:51] 调试: 「假装屏幕采集全黑」已开启
[18:06:51] 调试: 「假装不在安全桌面上」已开启
[18:06:51] 当前是 Windows 登录界面窗口（画在安全桌面上，抓不到），不切换采集目标
[18:06:51] 统计: 19.0 fps @ 1920x1072 | ... | 已发 248 帧
[18:07:01] 统计: 19.0 fps @ 1920x1072 | ... | 已发 430 帧
```

### ②.4 控制台会话被重建 → 服务卡在死会话里，投屏永远起不来（2026-12-02 修复）⭐

**症状**：平板突然变 `0 fps`，而且**再也不会自己恢复** ——
不管等多久、重启平板 App 都没用，**必须重启 Windows 服务**才能恢复。

**关键指纹**（和服务日志一起看，1 分钟就能定位）：

```
[18:29:09] 物理控制台会话（按窗口站名识别）= 2      ← 控制台会话从 3 变成了 2
[18:29:10] Agent 已退出，退出码 = 0x00000000 (0)     ← 代理被连带杀掉了
[18:29:11] 在会话 3 中启动 Agent（用户: unknown…）
[18:29:11] CreateProcessAsUser 失败: 5               ← ACCESS_DENIED
[18:29:12] 在会话 3 中启动 Agent…
[18:29:12] CreateProcessAsUser 失败: 5
...                                                   ← 每秒重试，无限循环
```

`qwinsta` 一看就明白：

```
 services        0  Disc
>rdp-tcp#0       1  Active
 console         2  Conn      ← 控制台会话现在是 2
```

#### 根因：会话 3 被销毁、变成了 2，而服务还指着 3

物理控制台会话被销毁/重建时，**会话号会变**（实测 3 → 2）。
Windows 会连带杀掉旧会话里的所有进程 —— 我们的代理就是这么死的。

然后服务陷入了死循环：

1. `_currentSessionId` 一直停在 **3**（已经不存在的会话）；
2. `CheckConsoleSessionChanged()` —— 唯一会重新确认控制台会话的地方 ——
   **只在代理还活着的时候才调用**（`if (_agentPid != 0 && IsProcessAlive(_agentPid))`）。
   代理一死，这条路就再也没人走了；
3. `CanLaunchIn(3)` 乐观地返回 **true**：
   `WTSQueryUserToken(3)` 确实失败（没人登录），
   但 `TryCreateSessionSystemToken(3)` **照样成功** ——
   它只是复制令牌再改 `TokenSessionId`，**根本不检查那个会话还存在**；
4. `CreateProcessAsUser` 于是返回 **ACCESS_DENIED (5)**（会话不存在了）；
5. 失败后**没有退避**，每秒重试一次 → 永远出不来。

#### 修复（服务侧）

1. **代理死了也要重新确认控制台会话**（这正是代理会死的原因）：

   ```csharp
   // 代理已退出 → 先看控制台会话是不是换了
   if (_preferConsole)
   {
       uint consoleNow = GetPhysicalConsoleSessionId();
       if (consoleNow != 0 && (int)consoleNow != _currentSessionId)
       {
           // 立刻搬家，不等 5 秒去抖 —— 代理已经死了，没什么可抖的
           _currentSessionId = 0;   // 让下一次 EnsureAgent 在新会话里重新拉起
           _nextStartAt = DateTime.UtcNow;
           return;
       }
   }
   ```

2. **新增 `SessionExists(sessionId)`**（走 `WTSEnumerateSessionsW`）：
   会话不在列表里 → 一定拉不起来。
   `CanLaunchIn()` / `CanLaunchInSession()` 都先查这一条。

3. **启动前再确认一次**：`_currentSessionId` 指向的会话没了 → 退回自动选择，
   而不是对着死会话硬拉。

4. **启动失败要能恢复**：`StartInSession()` 改成返回 bool，
   失败时把 `_currentSessionId` 清零（重新选会话）并**退避 5 秒**，
   不再每秒无限重试刷屏。

5. **顺手修了个内存泄漏**：`WTSEnumerateSessionsW` 分配的内存以前从来不释放
   （`EnumerateSessions()` 每次调用漏一块）。现在用 `WTSFreeMemory` 释放。

#### 验证（内置调试开关）

```
%ProgramData%\ScreenLink\stale-session.flag   ← 写一个会话号（例如 3）
```

强制把"当前会话"指向它，模拟"控制台会话被销毁重建、服务还指着旧会话号"。
删掉文件即恢复正常。

**预期**：服务发现旧会话没了 → 重新挑一个新的控制台会话 → 1~2 秒内把代理搬过去。

实测（18:38:20，模拟"会话被销毁 + 代理被杀"）：

```
[18:38:20] 调试: 把当前会话强行指向 3（stale-session.flag）
[18:38:21] 物理控制台会话从 0 变成了 2（旧会话已消失），把代理搬过去
[18:38:22] Agent 已启动，PID=11952
[18:38:41] 平板端: 20 fps, 解码 92.7 ms
```

### ③ 顺手修掉的一个真 bug：链路断了不会重连

**症状**：平板端应用重启后，Windows 端代理再也不重连，
必须重启 Windows 服务才行。

**原因**：推流循环只在"发送失败"时抛异常去触发重连。
但控制台会话**没有画面**时，一帧都发不出去（`au is null` 直接 continue），
于是永远碰不到"发送失败"，代理就在那儿傻等 —— 接收循环早就在后台抛异常了，
可没人管它。

**修法**：推流循环每轮检查一次链路状态：

```csharp
if (_link.State != LinkState.Connected)
    throw new IOException($"链路已断开（状态 {_link.State}），重新连接");
```

**还要配套**：心跳（Ping）必须放在"有没有画面"之外。
原来 Ping 是在"发完一帧"之后发的 —— 没画面时连心跳也不发，
平板端 5 秒读超时 → 断开 → 重连 → 再超时，死循环。

现在心跳在循环开头无条件发（每 2 秒），平板端超时也从 5 秒放宽到 15 秒。

修完实测：

```
10:53:32 连接中断: 链路已断开（状态 Disconnected），重新连接；等待设备或自动重连…
10:53:32 检测到设备: 30481af8
10:53:33 已建立 USB 隧道: 127.0.0.1:52134 → 平板:5000
10:53:33 链路状态: Connecting → Connected
10:53:33 已连接平板端，开始推流
```

## CAD（Ctrl+Alt+Del）→ 用户名/密码界面

目标是：**在平板上点一下，Windows 上出现用户名/密码输入框**，可以直接远程登录工位的机器。

### 目标永远是物理控制台，绝不碰 RDP 远程桌面

```csharp
int mySession = Win32.GetCurrentSessionId();
uint console = Win32.WTSGetActiveConsoleSessionId();
if (mySession != (int)console)
{
    // 当前在 RDP 会话 —— 锁它会把用户正在用的桌面踢掉。
    // 交给 Session 0 的服务用 SendSAS(FALSE) 发到物理控制台。
    SessionCatalog.RequestCtrlAltDel();
    return;
}
Win32.LockWorkStation();   // 锁控制台 → 用户名/密码界面
```

**`LockWorkStation()` 而不是 `SendSAS`**：
两者弹出来的东西不一样 ——
`LockWorkStation()` → **用户名/密码登录界面**（用户要的）；
`SendSAS(TRUE)` → **安全选项菜单**（切换用户/注销/任务管理器）。

实测日志：

```
收到 Ctrl+Alt+Del 请求
已锁定物理控制台会话（应显示用户名/密码登录界面）
会话1 状态=活动，触摸回传不可用，采集无画面，已发 CAD
```

### ⚠️ 抓到登录界面的三个必要条件

| 条件 | 说明 | 缺了会怎样 |
|---|---|---|
| **目标会话有已登录的用户** | `SendSAS` 需要 logon session，否则 `ERROR_NO_SUCH_LOGON_SESSION(1753)` | 什么都不会发生 |
| **会话有活的显示设备** | 没接显示器 / 没人登录 → 该会话不渲染任何东西 | 抓到的全是黑的 |
| **采集线程跟到安全桌面** | 锁屏后输入桌面从 `Default` 换成 Winlogon | 抓到的还是锁屏前的旧画面 |

第三个是最隐蔽的，见下。

### 🔑 坑 1：`OpenInputDesktop` 一直 ACCESS_DENIED

经典写法：

```csharp
OpenInputDesktop(0, false,
    DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_SWITCHDESKTOP | DESKTOP_CREATEWINDOW);
```

在**服务/代理进程**里直接 `ACCESS_DENIED (5)`。
原因：`DESKTOP_SWITCHDESKTOP` 和 `DESKTOP_WRITEOBJECTS` 是**同一个位**（0x100），
没法只要后者；而"切换桌面"这个权限只有交互式用户（和窗口站属主）才有。

**症状极具误导性**：采集线程从来没成功切到输入桌面，
会话锁屏后抓到的永远是锁屏前的旧画面 —— 看起来就像"CAD 没生效"。

**修法**：逐级放宽访问掩码重试：

```csharp
uint[] InputDesktopAccess = {
    DESKTOP_READOBJECTS|DESKTOP_WRITEOBJECTS|DESKTOP_CREATEWINDOW,  // 0x0301
    DESKTOP_READOBJECTS|DESKTOP_WRITEOBJECTS,                      // 0x0101
    DESKTOP_READOBJECTS,                                           // 0x0001
    MAXIMUM_ALLOWED,
};
```

修完日志从
`切到交互式桌面失败: OpenInputDesktop 失败 err=5`
变成
`桌面: 已切到输入桌面（窗口站 WinSta0，桌面 Default）`。

### 🔑 坑 2：桌面换了，但 DC 还绑在旧桌面上

`SetThreadDesktop` 成功 ≠ 抓得到新桌面。
**内存 DC 和 DIB section 是创建时绑定在某个桌面上的**，
不重建的话 `BitBlt` 抓的还是旧桌面的内容。

```csharp
// ScreenCapture.EnsureBitmap
IntPtr curDesk = Win32.CurrentThreadDesktop();
if (_memDC != IntPtr.Zero && 尺寸没变 && _bitmapDesk == curDesk) return;
ReleaseBitmap();      // 桌面变了 → 全部重建
```

### 🔑 坑 3：安全桌面上的"黑屏"被误判成"抓不到屏幕"

我们有个启发式：屏幕 DC 抓出来全黑 → 自动改抓前台窗口
（RDP 会话里屏幕 DC 读不到东西的老问题）。

但**会话锁屏后，凭据界面就画在安全桌面上，画面偏黑是正常内容**。
这时退回抓窗口，用户看到的反而是锁屏前的旧桌面 —— 永远看不到登录界面。

```csharp
if (ScreenCapture.IsBlank(nv12) && !Win32.IsSecureDesktop()) { /* 退回抓窗口 */ }
```

> ⚠️ **这个判断曾经判错过，直接导致了一次 40 分钟的断链** ——
> `IsSecureDesktop()` 依赖调用线程所在的桌面 + 需要 `OpenDesktop("Default")` 的权限，
> 在物理控制台停在登录界面时误判成"不是安全桌面" → 切到 LogonUI 窗口 → 一帧都发不出去。
> 详见 [②.3 投屏一段时间后断链](#23-投屏一段时间后断链平板-fps-变-02026-12-02-修复-)。

现在的判据（与调用线程无关，也不依赖额外权限）：

```csharp
// Win32.IsSecureDesktop()：看输入桌面的名字
IntPtr h = OpenInputDesktop(0, false, access);
string name = GetUserObjectName(h);       // "Default" 或 "Winlogon"
return !name.Equals("Default", StringComparison.OrdinalIgnoreCase);
```

另外还加了一道保险：**就算走进了"退回抓窗口"分支，也绝不切到登录界面窗口**
（`ScreenCapture.IsLogonWindow()`，按标题 + 进程名判断）。

### 平板端的提示

* `Status(0x19)` 新增两个标志位：
  * `NoPicture (0x2)` —— Windows 端采集不到画面（控制台没人登录等），
    平板显示「Windows 端采集不到画面：物理控制台会话里没有已登录的用户」；
  * `CtrlAltDelFailed (0x8)` —— CAD 送达失败（目标会话没有登录用户），
    平板弹 toast「Ctrl+Alt+Del 送达失败：目标会话没有登录用户」。

## 「完全退出」按钮：以及为什么它退出后不会又被拉起来

平板端设置面板底部有 **「完全退出 ScreenLink」** 按钮（红色），点一下会：

1. 在设备上写一个**退出标记**文件；
2. 停掉前台服务（撤下常驻通知、关掉 5000 端口、停解码器）；
3. 关闭 Activity 并清掉最近任务里的卡片。

### ⚠️ 为什么需要那个标记文件

Windows 端为了做到"插上 USB 就自动投屏"，**每次重连前都会**：

```csharp
await _adb.LaunchAndroidAppAsync(serial);   // adb shell am start -n com.screenlink.android/.MainActivity
```

所以光是关掉 App 没用 —— 用户一退出，Windows 端发现连接断了 → 重连 → **又把它拉起来了**。
（实测就是用户反馈的"退出后又会自动拉起来"。）

**解决办法**：退出时在**应用专属外部目录**写一个带时间戳的标记文件，
Windows 端在拉起之前先问一句：

```
/sdcard/Android/data/com.screenlink.android/files/quit.flag
```

* 用外部专属目录而不是内部存储 ——
  内部存储要用 `adb shell run-as` 读（要求 APK 可调试，release 版不行）；
* 标记里存**时间戳**，Windows 端据此判断是否过期（默认 6 小时），
  免得用户清了应用数据之后永远拉不起来；
* **用户手动打开 App 时清掉标记** —— 那就是用户又想看投屏了。

### ⚠️ 退出 ≠ 永久：拔插 USB 就算「重新开始」

用户的需求是"**退出后默认不再打开，但拔了 USB 再插上可以再次拉起**"。

实现：Windows 端的监督循环每秒查一次 `adb devices`，
**设备从列表里消失时**（= USB 拔了）记一个 `_deviceDisappeared` 标记；
下次设备回来时，如果带着"用户手动退出"的标记，就：

1. 清掉标记（`adb shell rm`）；
2. 恢复自动拉起 App。

拔线再插上是用户明确表达的"我又要看了"，比退出标记更优先。

### ⚠️ 退出后 Windows 端要「安静地等」，不能一直重连

早期实现里，代理看到退出标记后只是**打条日志**，然后照样建隧道、照样连 ——
平板端已经退出了，5000 端口没人监听，于是每 17 秒一轮
「连接 → 立刻断开 → 重连」，日志刷个不停。

现在的行为：

```csharp
if (quitRequested)
{
    if (!_quitLogged) { Log?.Invoke("平板端已手动退出，不再自动拉起…"); _quitLogged = true; }

    // 既不建隧道也不连 —— 连过去没人监听，只会不停地刷屏。
    await Task.Delay(2000, ct);
    continue;
}
```

* 代理**不退出** —— 退出了服务会立刻再拉起一个（退出码 0 不算崩溃），
  于是变成「拉起 → 看到标记 → 退出 → 再拉起」的死循环；
* 设备序列号的日志也只在**变化时**打（否则每 2 秒一条「检测到设备」）；
* 恢复的触发条件有两个：**拔插 USB** 或**在平板上重新打开 App**
  （App 启动时自己清标记，下一轮就恢复投屏）。

实测（2026-12-03）：点「完全退出」→ Android 端前台服务停、通知撤、5000 端口关、
`quit.flag` 落盘；Windows 端日志只留两行且不再增长；
在平板上重新打开 App → 标记自动清除 → 3 秒内恢复 19 fps。

实测日志（`adb usb` 可以模拟拔插 —— 它会重启设备上的 adbd，
设备短暂从 `adb devices` 里消失）：

```
[21:18:39] 检测到设备: 30481af8
[21:18:39] 平板端已手动退出，不再自动拉起（拔插 USB 可恢复）   ← 退出后不拉起
[21:18:41] 等待安卓设备接入 USB…（插上后自动投屏）              ← 拔线
[21:18:42] 检测到设备: 30481af8                             ← 插上
[21:18:42] 检测到 USB 拔插，清除平板端的「已手动退出」标记，恢复自动投屏
[21:18:45] 平板端: 16 fps                                    ← 投屏自动恢复
```

手动打开 App 后也会恢复正常：

```
标记文件: （空）
[21:12:21] 统计: 17.0 fps @ 1920x1072 | ... | 已发 1082 帧
```

> 通知栏里也有一个「退出」按钮（不用打开 App 就能关）。

## 输入注入的两种方式（2026-12-02）

Windows 把**安全桌面**（Winlogon 的登录界面、UAC 弹窗）和普通桌面隔开了：
安全桌面只接受**物理键盘**的输入，程序伪造的按键（`SendInput`）会被 SAS 过滤器
直接拒掉（`err=5 ACCESS_DENIED`）。

这是目前**唯一**还没解决的能力缺口 —— 别的机器上也一样，
所以两种方式都留着：

| 配置 `InputMethod` | 行为 | 需要驱动 |
|---|---|---|
| `auto`（默认） | 装了虚拟 HID 就用它，没装就用 SendInput | 否 |
| `sendinput` | 强制只用 SendInput（**现有方式**） | 否 |
| `virtualhid` | 强制只用虚拟 HID（不可用时降级并记日志） | 是 |

### 代码结构

```
windows/ScreenLink.Windows.Core/Input/
  IInputInjector.cs        接口 + InputMethod 枚举
  SendInputInjector.cs    现有方式（包一层 ScreenCapture 的静态方法）
  VirtualHidInjector.cs    虚拟 HID 客户端（找设备 + HidD_SetFeature）
  HidKeyboardMap.cs       VK/Unicode → HID 用法（美式布局降维）
  InputInjectorFactory.cs  按配置选后端

windows/ScreenLink.VirtualHid/         旧的内核驱动（KMDF + VHF）—— **已废弃**
windows/ScreenLink.VirtualHidUmdf/    现在的驱动：UMDF HID miniport（MsHidUmdf + ScreenLinkHidUmdf.dll）
                                      构建脚本 build-umdf.ps1，装/卸走 VirtualHidDriverInstaller
```

`LinkSessionRunner` 只认 `IInputInjector` 接口，切换后端不用改业务代码。

**注入通道用的是 HID 的 feature 报告**（不是自定义 IOCTL）：
驱动暴露一个标准 HID 键盘 + 一个厂商自定义的 feature 报告，
用户态用 `HidD_SetFeature` 把"当前按下的键"送进去，能在安全桌面（登录界面 / UAC）打字。

⚠️ **所有报告都带 1 字节 report ID 前缀**：Input 9 / Feature 9 / Output 2 字节。
`HidD_SetFeature` 必须传 **9 字节**（传 8 → `err=87`）。
旧文档曾写"没有 Report ID / 8 字节"，那是废弃的 KMDF+VHF 路线，不要照着做。

⚠️ **找设备必须走接口 GUID + `DIGCF_DEVICEINTERFACE`（0x12）**：
本机（Windows 11 build 26300）上曾出现过 `SetupDiGetDeviceInterfaceDetail`
一律返回 `ERROR_INVALID_USER_BUFFER(1784)` 的情况，于是改走 HIDClass 类枚举 +
实例 ID 拼路径。后来查明是 `SP_DEVICE_INTERFACE_DETAIL_DATA.cbSize` 没设对。
现在走接口枚举，设备实例 ID 形如 `HID\HIDCLASS\1&<hash>&<n>&0000`，
**不含 VID/PID**（mshidumdf 路线不再生成 `HID\VID_534C&PID_0001\`），
按实例 ID 字符串找设备的代码一律失效；VID/PID 只能靠 `HidD_GetAttributes` 确认。
打开设备用 `GENERIC_WRITE`（`GENERIC_READ` / `READ|WRITE` 一律 `err=5 ACCESS_DENIED`）。

（顺带记一笔：`GUID_DEVINTERFACE_HID` 是 `{4D1E55B2-**F16F**-11CF-...}`，
写成 `F16D` 就一条 HID 设备都找不到 —— 这个坑踩过一次了。）

### 自动降级 / 自动升级

* 代理启动时探测一次驱动在不在；
* **每 10 秒重新探一次** —— 代理跑着的时候把驱动装上，
  不用重启服务就自动切到虚拟 HID（日志：「检测到虚拟 HID 驱动，切到虚拟 HID 注入方式」）；
* 驱动不在就用 SendInput，**一切照常**，没有任何功能损失。

日志里能直接看出当前用的哪种：

```
[22:19:24] 输入注入方式: SendInput（未检测到虚拟 HID 驱动）
```

### 虚拟 HID 的能力边界

* **只做键盘**。鼠标不归它管 —— 安全桌面本来就允许鼠标注入
  （SAS 过滤器只拦键盘），而且虚拟 HID 鼠标是"相对位移"，
  我们传的是桌面绝对坐标，对不上。
* **非 ASCII 字符（中文）没法用 HID 表达** —— 键盘只能说"按了哪个键"。
  中文要走「中文由 Windows 组合」模式（平板只推拼音按键，
  Windows 自己的输入法负责组合上屏），这正是真键盘的行为。

详见 `windows/ScreenLink.VirtualHid/README.md`。

### 当前进度（2026-12-03）

### 历史：KMDF + VHF 路线（2026-12-14 已废弃）

> 下表是 12-04 时的进度快照。**内核驱动路线已废弃**：本机开着 HVCI（内存完整性），
> test-signed 内核镜像在 `MiVerifyImageHeader` 被拒（487 / `0xC000026C`），压根到不了 `DriverEntry`；
> 而 UMDF 上层过滤器 + `vhf.sys` 又因 VHF 句柄过 IPC 回绕成 `0x00000000` 走不通。
> 现在改走**微软官方 UMDF HID miniport**（`MsHidUmdf.sys` + 我们的 `ScreenLinkHidUmdf.dll`）。
> 保留此表是为了说明"为什么放弃了这条路"；现状见 `windows/ScreenLink.VirtualHidUmdf/README.md`
> 和 `AGENTS.md` 第五节。

| 部分 | 当时状态 | 现在 |
|---|---|---|
| 抽象层（两种后端 + 配置 + 自动降级/升级） | ✅ 完成并验证 | ✅ 保留 |
| HID 键位映射（VK/Unicode → HID 用法） | ✅ 完成，36 条映射自检全对（`MfTest hidmap`） | ✅ 保留 |
| 用户态客户端（找设备 + `HidD_SetFeature`） | ⚠️ 当时走 HIDClass 类枚举 + 实例 ID 拼路径 | ✅ 改走接口 GUID + `DIGCF_DEVICEINTERFACE`；报告 9 字节（含 report ID） |
| 内核驱动源码 | ✅ KMDF + VHF（比 KMDF HID minidriver 简单） | ❌ **已废弃**，改走 UMDF HID miniport |
| 编译出 `.sys` | ✅ 完成（33 KB，NuGet WDK + Zig cc） | ✅ 改成 `build-umdf.ps1` 编用户态 DLL（cl + WDK 头文件） |
| 签名 + 装驱动包 | ✅ `Inf2Cat` + `signtool` + `pnputil /add-driver`（`oem51.inf`） | ✅ `New-FileCatalog` + `signtool`；装/卸走 `VirtualHidDriverInstaller`（不用 pnputil / devcon） |
| 设备节点（`root\ScreenLinkVirtualHid`） | ⏳ 当时需要重启（`SetupDiCreateDeviceInfo` 返回 `0xE0000201`） | ✅ 已修：自己实现 devcon 的两步（`DIF_REGISTERDEVICE` + `UpdateDriverForPlugAndPlayDevices`），设备改为 `Root\ScreenLinkHid`，无需重启 |
| 运行时验证（安全桌面能打字） | ⏳ 等设备节点出来之后才能验 | ✅ `MfTest.exe hidkey` 端到端通过（NumLock LED 回传 3 次翻转） |

**现在的验收信号**：驱动日志 `LED 状态回传 0x00000001` ↔ `0x00000000` 交替出现 ——
跨会话、跨安全桌面都成立。本 shell 在 RDP 会话，`GetAsyncKeyState` 看不到按键，
LED 回传是唯一可靠的跨会话验证。

## 平板端的显示问题排查

采集端本身是对的（可以用 `save-frame.flag` 把当前帧存成 PNG 核对：
`%ProgramData%\ScreenLink\save-frame.flag` → 代理下一帧存成
`frame-HHmmss-WxH.png`）。如果存出来的图是对的、而平板上看着不对，
问题就在平板这一侧。

### ⓿ 点「⌨ 键盘」按钮 App 直接退出（2026-12-02 修复）⭐

**症状**：点右下角的键盘按钮 → App 立刻闪退（"程序退出"）。
logcat 里：

```
E AndroidRuntime: java.lang.StackOverflowError
	at com.screenlink.android.ConsoleInputView$BridgeConnection.getEditable(ConsoleInputView.kt:74)
	at com.screenlink.android.ConsoleInputView$BridgeConnection.getEditable(ConsoleInputView.kt:74)
	... 同一个栈帧重复上千次
```

**根因：一个 Kotlin 名字解析的坑**。

```kotlin
private inner class BridgeConnection : BaseInputConnection(this@ConsoleInputView, true) {
    override fun getEditable(): Editable = editable   // ❌
    ...
}

/** 本地占位缓冲 */
private val editable = SpannableStringBuilder()
```

`BaseInputConnection` 有个 `getEditable()` 方法，在 Kotlin 里它看起来就是个
叫 `editable` 的属性。**内部类的成员优先于外部类的同名属性** ——
所以这里的 `editable` 解析到了**我们刚刚覆盖的 `getEditable()` 自己**，
于是 `getEditable()` 无限递归自己 → `StackOverflowError`。

为什么偏偏是"点键盘按钮"才崩：只有 IME 真的去用这个 InputConnection 时
才会调到 `getEditable()`，而点按钮正是让 IME 弹出来的动作。

**修法**：把外部的占位缓冲改名，彻底避开这个名字，并且**显式限定外部类**：

```kotlin
private val placeholderEditable = SpannableStringBuilder()

override fun getEditable(): Editable = this@ConsoleInputView.placeholderEditable
```

**再加一道保险**（这类问题不该让用户看到闪退）：

```kotlin
/** 输入桥接的兜底：任何异常都不许把 App 打死。 */
private inline fun guard(what: String, block: () -> Boolean): Boolean = try {
    block()
} catch (t: Throwable) {          // ← 必须是 Throwable：StackOverflowError 是 Error
    android.util.Log.e("ConsoleInputView", "$what 出错（已忽略）: $t")
    true
}
```

`commitText` / `deleteSurroundingText` / `sendKeyEvent` 全部走这个 guard。

> **教训**：Kotlin 里"看起来像属性的方法"（`getXxx()`）会和外部类的同名属性
> 抢名字，内部类优先。给外部字段起名时避开这类 getter 名，或者一律写
> `this@Outer.xxx` 显式限定。

### ⓵ 键盘按钮挪到顶栏：别再误触（2026-12-03 修复）⭐

**症状**：点 Windows 的「开始」按钮时，**软键盘老是跟着弹出来**。

**两个原因叠在一起**：

| 元凶 | 位置 | 危害 |
|---|---|---|
| 「⌨ 键盘」按钮 | 画面**右下角** | 正压在屏幕底部 —— 也就是 Windows 任务栏所在的区域，点两下就误触 |
| 隐藏的 `ConsoleInputView` | 画面**左下角** 240dp×40dp | 点到它 → EditText 获得焦点 → **输入法自动弹出**（Windows 的「开始」也在左下角） |

**修法**：

* 「⌨ 键盘」按钮**挪到顶栏**，和「1:1」「C-A-D」「⚙」并排；
  屏幕底部从此干干净净，点 Windows 任务栏不会有任何误触；
* 隐藏的输入框缩到 **1dp×1dp**、挪到画面左上角、并且 `clickable="false"`
  —— 它只是用来"骗"输入法弹出来的，不需要占地方，更不能挡触摸。

实测（2026-12-03，`adb shell input tap` + `dumpsys input_method`）：

| 操作 | 结果 |
|---|---|
| 点顶栏「⌨」 | `mInputShown=true` —— 键盘正常弹出 ✓ |
| 收起键盘后点画面左下角 | `mInputShown=false` —— **不再误弹** ✓ |
| 点顶栏「1:1」 | 画面按原始像素显示（上下留黑边）、放大提示消失、按钮高亮 ✓ |
| 点顶栏「C-A-D」/「⚙」 | 正常 ✓ |
| 点顶栏状态文字 | 底部详情折叠/展开 ✓ |
| 点提示条 | 小窗模式下退出小窗 / 否则切 1:1 ✓ |

### ⓶ 提示条挪到顶栏下面 + 去掉「输入不生效」那条（2026-12-03 修复）⭐

**症状一**：那条橙红色的提示（"Windows 停在登录界面…"）**浮在画面的上边**，
正好压在 Windows 画面的顶部 —— 白占一条，还把内容挡掉。

**症状二**：提示内容本身也过时了 —— 它说"平板上的点击/键盘都不生效，
请在工位上登录"，但**远程登录、C-A-D、虚拟 HID 驱动都已经做完了**，
输入能直接进安全桌面，不需要再拿一条红字提醒用户去工位。

**改法**：

* 提示条从 `surfaceContainer`（画面容器里，`layout_gravity="top"`）
  挪到顶栏**下面**（新增 `topBarWrap` 竖向容器，装着状态栏 + 提示条）——
  它在画面**之上**，一点都盖不到画面；
* **删掉 `state.secureDesktop` 那条提示**（不再弹红字）；
  状态改成顶栏状态行末尾一个不起眼的小标记：
  `接收中 | 1920x1072 | 18 fps | 延迟 57 ms | 登录界面`；
* 剩下的提示（小窗模式 / 采集不到画面 / 会话断开 / 画面被放大）文案**缩短**，
  一行放得下（长了会被截断，提示反而失效）；
* 颜色从刺眼的 `#CCB03000` 改成暗琥珀 `#B0761F00`，跟深色顶栏融在一起；
* 点提示条的行为不变：小窗模式下退出小窗，否则切 1:1。

### ⓷ 「画面被放大」提示只显示 10 秒 + 全屏模式（2026-12-03）⭐

**① 放大提示 10 秒后自动消失**

「画面被放大 1.6× → 点此切 1:1，文字才清晰」是个**建议**，不是错误，
一直挂着很烦人。现在：提示出现时记一个时间戳，**满 10 秒自动隐藏**。

```kotlin
if (rawUpscaleAdvice.isEmpty()) upscaleHintSince = 0L
else if (upscaleHintSince == 0L) upscaleHintSince = now
val upscaleExpired = upscaleHintSince != 0L && now - upscaleHintSince >= 10_000
```

用户切到 1:1（提示没了）会把时间戳清零；下次再放大又会提示 10 秒。

**② 全屏模式（顶栏加「⛶」按钮）**

全屏 = 隐藏顶栏 + 底部详情栏，画面占满整屏。

* 全屏后**上下两条都自动隐藏**（3 秒后自动藏回去）；
* **手指滑到屏幕顶部** → 顶栏临时出现；
  **滑到底部** → 详情栏临时出现；
  （看手指的**当前位置** `event.rawY`，离上下边缘 72dp 以内就算"滑到边缘"）
* 退出全屏：**返回键**，或者滑出顶栏后点「⛶」。

> 实现要点：触摸事件**不能被吃掉** —— 滑到边缘只是把栏拉出来，
> 触摸照常转发给 Windows（`handleTouchEvent` 不受影响）。

### ⓸ 开机自启 + 抢占全屏（2026-12-03）⭐

**① 开机自启**

新增 `BootReceiver`（`BOOT_COMPLETED` → 拉起前台服务），
manifest 里加 `RECEIVE_BOOT_COMPLETED` 权限和 receiver 注册。

> ⚠️ MIUI 还有一层「自启动管理」：系统设置 → 应用管理 → 自启动，
> 默认可能是关的，需要用户手动允许一次（代码绕不过去）。

**② 抢占全屏：MIUI 自由小窗 → 全屏**

这里踩了三个坑，一个比一个隐蔽：

| 坑 | 现象 | 真相 |
|---|---|---|
| 小窗**判不出来** | `checkSmallWindow()` 永远返回 false | MIUI 自由小窗是**系统级缩放**：应用的**视图布局仍是全屏尺寸**（3048 宽），只是整个窗口被缩小到 ~1920 宽显示。所以 `container.width / screenWidth` = 1.0，**永远判不出小窗** |
| `setInMultiWindowMode(false)` | `NoSuchMethodException` | 这个 ROM 的 Activity **没有**这个方法 |
| `setInFreeFormMode(false)` | `NoSuchMethodException` | 同上，也没有 |

⇒ 正确的做法：

* **小窗判定**换成 `currentWindowScale()` 用的那个信号 ——
  **窗口 bounds 超出屏幕**（left=558、right=3606，屏幕只有 3048 宽）；
* **全屏 API**用 MIUI 专有的
  `Activity.requestFullscreenMode(int, OutcomeReceiver)`，
  常量 `FULLSCREEN_MODE_REQUEST_ENTER = 1`（退出是 `= 0`）；
  参数类型用反射现取（`OutcomeReceiver` 是内部接口，写死类名容易对不上）；
* **重试 3 次**（每次间隔 600 ms）—— MIUI 有时第一次不生效；
* `onResume` 时如果还在小窗，再请求一次。

> 找 API 的办法：反射列出 `javaClass.methods` 里带
> Multi / FreeForm / FullScreen / WindowMode 的方法，
> 再列 `javaClass.fields` 里的 int 常量 —— 一次就定位到了。

实测：启动后 MIUI 自由小窗 → 自动拉回全屏 ✓

### ① MIUI 小窗 / 分屏

MIUI 很容易把应用塞进小窗（窗口只占屏幕一部分，左边露出桌面）。
投屏类应用**必须全屏运行**，否则：

* 画面只占屏幕的一部分；
* SurfaceView 在小窗里是独立的 BLAST 图层，系统不一定合成它 → 全黑。

App 里的处理：

* 检测：`container.width / 真实屏幕宽度 < 92%` → 判定为小窗；
  注意**不能**用 `resources.displayMetrics`（分屏里它返回的是**窗口**尺寸），
  要用 `windowManager.maximumWindowMetrics`（API 31+）或 `Display.getRealMetrics`；
* 尝试退出：反射调用隐藏 API `Activity.setInMultiWindowMode(false)` + 沉浸式全屏；
* 退不出去就提示用户点最近任务里的「全屏」。

### ② 清晰度：源分辨率 vs 平板分辨率

控制台是 **1920×1080**（控制台显示器的原生分辨率）。

| 平板姿态 | 可用宽度 | 放大倍数 | 效果 |
|---|---|---|---|
| 横屏 | 3048 | 1.59× | 画面大但文字发虚 |
| **竖屏** | **2032** | **1.03×** | **几乎 1:1，又大又锐利** |

所以「平板竖屏 + 原始分辨率(1:1)」是最清晰的组合。

App 里的两个开关：

* **原始分辨率(1:1)** —— 视频按原始像素显示，不放大，文字锐利，
  但画面只占屏幕的一部分（1920 宽 vs 平板 3048 宽）；
* **适应屏幕（默认）** —— 铺满容器，画面大，但源分辨率小于屏幕时会发虚，
  提示条会告诉你放大倍数并建议开 1:1。

### ③ 「画面很模糊」的真正原因：不是码率，是放大（2026-12-02 实测）

用户反馈"屏幕非常模糊，能否提高码率"。**码率不是瓶颈**：

| 设定码率 | 实测码率 | 说明 |
|---|---|---|
| 8 Mbps | **3.6 Mbps** | 设定值只是"上限/目标" |
| 24 Mbps | **4.0 Mbps** | 画面简单时用不到那么多 |

微软软件 H.264 编码器（`mfh264enc.dll`）**不实现 ICodecAPI**，
码率只能通过媒体类型属性 `MF_MT_AVG_BITRATE` 表达，
而它默认是**变码率**：画面简单（静态桌面）时实际码率远低于设定值，
剧烈变化（滚动、视频）时才接近设定值。

所以判断画质要看日志里的**实测码率**，不能看配置值。
（为此在 `LinkSession` 加了 `BytesSent` 计数，代理日志每 10 秒打印实测码率。）

**真正的模糊来源是放大**。控制台 1920×1072 投到 3048 宽的平板上，
横屏铺满 = **放大 1.59×** —— 插值出来的，文字必然发虚，
**加多少码率都救不回来**（源里就没有那么多像素）。

实测（同一块时钟区域，平均 |Laplacian| 越大越锐利）：

| 模式 | 锐度 |
|---|---|
| 全屏铺满（1.59× 放大） | 7.99 |
| 全屏 1:1（原始像素） | **16.27（+104%）** |

**已做的改进**：

* 码率设定值 8 → **24 Mbps**（对滚动/视频等高动态内容确实有用）；
  编码器的输出缓冲从 8MB 提到 **32MB**（GOP 内所有帧是一次性写出来的，
  缓冲不够大会 `MF_E_TRANSFORM_NOTACCEPTING`）；
* 顶栏新增 **「1:1」快捷按钮**（原来那个开关藏在齿轮设置里，
  用户看到"发虚"根本想不到去那里找）；
* 提示条改成**可叠加**：以前"画面被放大"的提示排在最后，
  而"停在登录界面"排在最前 —— 控制台停在登录界面时（最常见的投屏状态）
  永远只看得到前一条，用户完全不知道画面被放大了 1.6 倍；
* 放大倍数改按**实际显示在屏幕上的尺寸**算：
  * 不能拿整个屏幕去除（画面是等比缩放居中的 letterbox）；
  * **MIUI 的自由小窗（freeform）是系统级缩放** —— 窗口布局仍是 3048 宽，
    但显示时被缩小到约 1920 宽。应用内部量到的尺寸全是缩放前的，
    会误报 1.6×（实际屏幕上已经是 1:1）。
    判据：窗口 bounds 超出屏幕（实测 `Rect(558,318 - 3606,2350)` vs 屏幕 3048 宽）
    → 缩放系数 = (屏幕宽 − 2×左边距) / 窗口宽 = 0.634。

### ④ 预锐化：把放大的插值模糊提前抵消掉（2026-12-03）

光有「1:1」不够 —— 1:1 时画面小一圈，很多人不愿意一直用小画面。
**放大显示**才是默认状态，而放大必然要插值，插值必然模糊。

所以在**编码之前**先锐化一次（unsharp mask）：

```
out = Y + amount × (Y − blur(Y))      blur = 4 邻域十字模糊（半径 1）
```

只锐化**亮度平面**（色度是 2×2 下采样的，锐化色度只会放大色块噪点）。

这是图像缩放的标准做法（*pre-sharpen before upscale*）：
把边缘提前"顶回来"，抵消掉平板端那次插值带来的模糊。

实现：`ScreenCapture.SharpenLuma()`（裸指针 + 定点整数运算，
1920×1072 一帧约 **5 ms**），在 `BgraToNv12` 之后调用。
配置项：`Sharpen`（0 = 关闭，默认 **0.6**）。

实测（`MfTest.exe sharpen`，Y 平面平均 |Laplacian|，越大越锐）：

| 强度 | 边缘能量 | 相对提升 | 耗时 |
|---|---|---|---|
| 0（关闭） | 39.18 | 1.00× | — |
| 0.3 | 43.62 | 1.11× | 5~15 ms/帧 |
| **0.6（默认）** | **45.49** | **1.16×** | ~6 ms/帧 |
| 0.9 | 45.67 | 1.17× | ~5 ms/帧 |

0.9 以后收益已经饱和（开始出白边），所以默认取 0.6。

**附带的好处**：锐化提高了图像的熵，编码器"舍不得"丢细节 ——
实测码率从 ~1.2 Mbps 涨到 **~4.5 Mbps**（同样 24 Mbps 的设定值），
也就是说同样的码率预算下，实际送出去的信息更多。

帧率代价：20 fps → 17~19 fps（锐化本身占 ~5 ms/帧）。

## 带宽根本不是瓶颈（2026-12-03 实测拆解）

有人问"USB 连接是 40 Gb/s 级别，为什么还只有 18 fps、码率才 4.5 Mbps？"

把采集链路逐段计时（代理日志里每 10 秒打一行「采集拆解」）：

```
统计: 18.0 fps @ 1920x1072 | 采集 47.8 ms, 编码 1.3 ms, 发送 0.2 ms
      采集拆解: BitBlt 37.6 + GetDIBits 0.9 + 转换 5.0 + 锐化 4.1 ms
```

| 环节 | 耗时 | 说明 |
|---|---|---|
| **BitBlt** | **37.6 ms** | ⬅️ **瓶颈**（占采集 79%） |
| GetDIBits | 0.9 ms | DDB → DIB 的拷贝 |
| BGRA → NV12 | 5.0 ms | 颜色转换（原来是 10.2 ms，改裸指针后降下来了） |
| 预锐化 | 4.1 ms | unsharp mask |
| 编码 | 1.3 ms | 微软软件 H.264 编码器 |
| **发送** | **0.2 ms** | ⬅️ 4.5 Mbps 在 0.2 ms 内发完，**带宽利用率 < 0.1%** |

结论：

* **USB 那几十 Gbps 一点没用上** —— 实际只跑 4.5 Mbps，发送 0.2 ms；
* **画质不是被带宽限制的** —— 码率由编码器的内容驱动决定
  （微软软件编码器不实现 `ICodecAPI`，实测 `E_NOINTERFACE`，
  24 Mbps 的设定值只换来 4.5 Mbps 实际），加带宽一点用没有；
* **帧率是被抓屏卡住的** —— BitBlt 37 ms 决定了上限就是 ~25 fps。

### BitBlt 为什么这么慢

试过两个方向，**都没用**（都保留了）：

| 尝试 | 结果 |
|---|---|
| 不用 `GetDC(NULL)`（整屏 DC），改用目标显示器自己的 DC（`EnumDisplayMonitors` 的 `hdcMonitor`） | 34~37 ms → 34~37 ms，**没变化** |
| 去掉 `CAPTUREBLT`（不抓分层窗口） | 34~37 ms → **44~48 ms，更慢**（反了） |

剩下的解释：**屏幕处于锁屏状态**（安全桌面 / Winlogon），
它的画面不是 GPU 合成的，BitBlt 走的是软件路径；
而且这是**固定开销**（与分辨率无关）——
日志里那句「降分辨率对帧率没有帮助（抓屏有固定开销）」就是实测结论。

⇒ 要再往上走，得换成 **GPU 抓屏**（DWM 共享表面 / DXGI），
那是另一个量级的工程（而且只对交互式桌面有效，安全桌面用不了）。

## 画面颜色错乱（紫/绿）：NV12 的两个坑

**症状**：平板上 Windows 登录界面（蓝紫渐变壁纸）显示成**紫色/绿色**，
桌面上的彩色图标也偏色。

**根因**：BGRA→NV12 转换写错了两处。

### ① 色度平面必须是「交错」的（NV12 ≠ I420）

```csharp
// ❌ 错：写成了 I420 的分离平面
nv12[ySize + ci]        = U;      // 前半段全是 U
nv12[ySize + cSize + ci] = V;      // 后半段全是 V

// ✅ 对：NV12 是交错的 U,V,U,V...
int ci = (y / 2) * width + (x / 2) * 2;
nv12[ySize + ci]     = U;
nv12[ySize + ci + 1] = V;
```

编码器的输入类型是 `MFVideoFormat_NV12`，喂分离的色度 → **色度全错**。
（`H264Encoder.Nv12ToI420` 反向转换是按交错写的，说明输入本来就该是交错 ——
两边不一致，就出这个色偏。）

### ② 源缓冲的行距是 srcWidth，不是输出宽度

屏幕 1920×**1080**，而 H.264 要求 16 的倍数 → 输出 1920×**1072**。
如果按 1072 去读 1080 行的源数据，**每行都会错位** → 画面逐行剪切 + 色度算错。

```csharp
// BgraToNv12 增加源尺寸参数，读的时候用 srcWidth 当行距
public static void BgraToNv12(byte[] bgra, byte[] nv12, int width, int height,
                              int srcWidth = 0, int srcHeight = 0)
```

**只有控制台会话会暴露这个问题**（1920×1080，1080 不是 16 的倍数）；
RDP 会话之前是 2048×1216（都是 16 的倍数）所以看不出来。

## 安全桌面（Windows 登录界面）下无法注入输入

会话锁屏 / 停在登录界面时，输入桌面是 Winlogon 的**安全桌面**，
Windows **禁止任何程序注入键盘/鼠标**：

```
SendInput   → err=5 (ACCESS_DENIED)
keybd_event → 同样被拒
PostMessage → 凭据界面是 XAML 控件，不处理窗口消息
```

这是 Windows 的安全设计（安全桌面只接受物理键盘和 SAS），
RDP 能做到是因为它走 RDP 协议自己的输入通道。

所以：

| 场景 | 平板上能看到 | 平板的输入 |
|---|---|---|
| 控制台会话有已登录用户（桌面） | ✅ | ✅ 正常 |
| 控制台会话停在登录界面 | ✅ | ❌ 被系统拒绝 |

**做法**：

* 平板端给出明确提示（`Status(0x19)` 的 `SecureDesktop` 标志位），
  而不是让人对着没反应的界面猜；
* `tools/enable-console-autologon.ps1` —— 让控制台会话**开机自动登录**，
  这样永远不进安全桌面，投屏和控制都正常（**这是最省事的做法**）；
* `tools/CredentialTyper.cs` —— 用 **UI Automation** 直接往凭据界面里填密码
  （UIA 是写控件的值，不走输入队列，所以不受安全桌面的限制）。
  限制：Windows 11 的登录界面要先「选中用户磁贴」密码框才出现，
  而磁贴不支持 UIA 的 Invoke/SelectionItem 模式（只支持 ScrollItem），
  所以**需要磁贴已被选中**（例如 Windows 10 的传统凭据框，或已选中用户的会话）。

### CredentialTyper 是怎么编出来的

用 **Windows 自带的 csc.exe** 编译成 .NET Framework 小程序（7 KB）：

* 不用装任何运行库（Windows 必带 .NET Framework 4.x）；
* `UIAutomationClient.dll` 在 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\` 里，也是必带；
* 安装脚本 `tools/install-service.ps1` 会自动编译它。

```powershell
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF"
& $csc /nologo /target:exe /out:"CredentialTyper.exe" `
    /r:"$wpf\UIAutomationClient.dll" /r:"$wpf\UIAutomationTypes.dll" /r:"$wpf\WindowsBase.dll" `
    tools\CredentialTyper.cs
```

密码走 **stdin**（不进命令行，进程列表里看不到）。

### 「平板的输入不生效」怎么定位

分三种情况，日志会明确区分：

| 现象 | 原因 | 处理 |
|---|---|---|
| 日志 `键盘注入失败…err=5` + `前台窗口=0` | 会话**断开/锁定**了，没有前台窗口 → `SendInput` 被拒 | 让会话恢复活动（RDP 重连） |
| 日志 `键盘注入方式：窗口消息(安全桌面)` | 会话停在**登录界面**（安全桌面） | 见下 |
| 日志 `键盘事件: vk=0x41 字符=A` 且无失败 | **正常桌面**，注入成功 ✓ | — |

### 安全桌面（Windows 登录界面）下无法注入输入

会话锁屏 / 停在登录界面时，输入桌面是 Winlogon 的**安全桌面**，
Windows **禁止任何程序注入键盘/鼠标**：

```
SendInput   → err=5 (ACCESS_DENIED)
keybd_event → 同样被拒
PostMessage → 凭据界面是 XAML 控件，不处理窗口消息
```

这是 Windows 的安全设计（安全桌面只接受物理键盘和 SAS），
RDP 能做到是因为它走 RDP 协议自己的输入通道。

**所以「在平板上给 Windows 登录界面输密码」这条路在通用场景下走不通**，
我们试过并排除了：

| 尝试 | 结果 |
|---|---|
| `SendInput` / `keybd_event` | `ACCESS_DENIED (5)` |
| `PostMessage(WM_CHAR)` 到凭据窗口 | XAML 界面不处理窗口消息 |
| **UI Automation**（`tools/CredentialTyper.cs`） | 凭据界面是 XAML 的，UIA 只看得到时钟/日期/用户组，看不到密码框；用户磁贴只支持 `ScrollItemPattern`，无法 Invoke/Select |
| **`LogonUser` + `LOGONUI_INFO_4`** | 交互式登录只允许凭据提供程序调用；外部进程调用返回 `ERROR_INVALID_PARAMETER(87)`，传了结构体还会在 LogonUser 内部**访问冲突** |
| **`LogonUser`（网络登录）** | 本机一律返回 `ERROR_INVALID_PARAMETER(87)`（策略层面挡住），无法验证密码 |

> ⚠️ 踩坑记录：`LogonUser` 的**第 6 个参数是 `PLONG lpdwLogonType`（输出参数）**，
> 不是 `pLogonInfo`！传 NULL 会让内核往空指针写 → **访问冲突**，进程直接崩。

### 那怎么办：控制台自动登录

让**物理控制台会话开机就自动登录**，就永远不进安全桌面，
投屏、触摸、键盘全部正常：

```powershell
powershell -ExecutionPolicy Bypass -File tools\enable-console-autologon.ps1
```

脚本会交互式询问密码（不回显），写入
`HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon`，
并把 `screenlink.json` 切成 `AgentSession=console` + `LockSession=true`。
重启后生效。

> 代价：明文密码存在注册表里，只建议在受控的工位机器上用。
> 如果不能接受自动登录，就只能在登录界面**用物理键盘**登录
> —— 登录完成后平板上的输入立刻就正常了。

### 输入重复 / 丢字符 / 中文输不进去

**重复**：软键盘的 `commitText` 和按键事件是**两条独立路径**，
很多输入法（MIUI 就是）两条都会发 → 同一个字符发两遍（屏幕上出现 "aabb"）。
解决：在服务层按 `(字符, 150ms 窗口)` 去重。
注意**按下和抬起是同一个字符的两个事件**，去重时必须把随后的抬起也一起丢弃，
否则字符会卡住（按下没有抬起）。

**中文输不进去**（更隐蔽）：中文输入法是「拼音 → 候选 → `commitText(中文)`」。
如果把 IME 产生的按键事件继续交给视图，Activity 的 `dispatchKeyEvent` 会把
**拼音字母**原样转发到 Windows —— 那边收到的是 "zhongwen" 而不是 "中文"。

正确做法：**在 `InputConnection.sendKeyEvent` 里把 IME 的按键消费掉**
（返回 true，不让视图收到），只转发 `commitText` 的最终内容；
非字符键（回车/方向键）单独转发。

```
IME 发按键 ──► InputConnection.sendKeyEvent ──► 消费掉（不让视图收到）
IME 提交中文 ──► commitText("中") ──────────────► 转发给 Windows ✅
```

**丢字符**：按键之间要留间隔（真实键盘约 30ms）。
XAML 这类界面（Windows 登录界面就是）来得太快会把字符合并。
现在每次注入后 `Sleep(10ms)`（每字符 20ms ≈ 50 字符/秒）——
太大打字会发飘，太小会丢字。

### 那怎么办：三条路（业界标准）

| 方案 | 做法 | 需要什么 | 备注 |
|---|---|---|---|
| **A. 控制台自动登录**（推荐，最省事） | 注册表 `AutoAdminLogon` + 重启 | 一次性配置 | 会话一直有用户 → **登录界面根本不出现** → 投屏+交互全部正常 |
| **B. 虚拟 HID 驱动（UMDF 用户态）** | `MsHidUmdf.sys` + 我们的 `ScreenLinkHidUmdf.dll`（UMDF HID miniport） | **不需要 WDK 编译内核镜像、不需要开 testsigning**（HVCI 管不到用户态；正式分发仍需 attestation 签名） | 输入被系统当成真硬件，**唯一能进安全桌面**的路。ToDesk/向日葵/AnyDesk/RustDesk 都带这种驱动。旧的内核态 VHF 路线已废弃（HVCI 拒签），见 `AGENTS.md` 第五节 |
| **C. 凭据提供程序** | 注册一个 Credential Provider DLL，让 LogonUI 在安全桌面上加载它、由它提交凭据 | 只需注册表注册（**不需要驱动、不需要签名**） | 不写密码框（XAML 的 UIA 设不了值），直接提交凭据 |

我们已经把 **B 之外的所有准备工作**做完了：

* 桌面切换修正（`OpenInputDesktop` 用 `MAXIMUM_ALLOWED`，拿到 `DESKTOP_SWITCHDESKTOP` 权限）；
* `SoftwareSASGeneration=3` 策略 —— **没有它 `SendSAS(FALSE)` 返回成功但毫无作用**
  （Windows 默认只允许物理键盘产生 SAS）。加上之后 CAD 真的能把锁屏推进到登录界面；
* 远程登录协议（`RemoteLogon 0x1C`）：平板上输入账号密码 → Windows 端写自动登录配置 + 注销会话 → Windows 自己完成登录，登录成功后自动删掉注册表里的明文密码；
* 平板端「远程登录」对话框 + 登录界面提示。

**验证到的**：

```
SAS 生效：锁屏 → 登录界面（画面全变，153480 像素）
UIA 能看到密码框（IsPassword=true），但 XAML 不支持 ValuePattern → 设不了值
SendInput 在安全桌面上"返回成功但无效果"（点击后只有 32 个像素变化）
```

所以：**画面能拿到，输入进不去** —— 这是 Windows 内核的安全边界，
用户态的任何 API（SendInput / keybd_event / PostMessage / UIA）都绕不过。

## 采集相关的已知限制

- **RDP / 远程桌面会话下，抓整个桌面比抓窗口慢很多**：
  屏幕 DC 的读回要走 RDP 显示驱动，实测 126~254 ms/帧（5 fps）；
  而 `PrintWindow` 抓单个窗口是 70~110 ms。
  物理机上没有这个问题：屏幕 DC 读回只要 1~3 ms，能跑满 30 fps。
- 抓不到整个桌面时，程序会自动退回"抓最大的可见窗口"（并跳过输入法候选框、
  桌面外壳这类内容为空的辅助窗口）。
  **登录界面窗口（LogonUI）也在被跳过之列** —— 它在安全桌面上，抓过来是黑的，
  切过去就等于把整条链路打死（详见 ②.3）。

## 排查「平板 fps 变 0 / 画面冻结」

按这个顺序查，三步就能定位：

### 1️⃣ 先分清是"Windows 停发"还是"平板不解码"

看 Windows 侧代理日志（`C:\ProgramData\ScreenLink\logs\agent-YYYYMMDD.log`）里的
「统计」行：

```
统计: 18.0 fps @ 1920x1072 | 采集 46.7 ms, 编码 1.3 ms, 发送 0.1 ms | 链路往返(RTT) 9.1 ms | 已发 2066 帧 | 实测码率 3.9 Mbps (设定 24.0 Mbps, 均帧 27 KB)
```

| 观察到的 | 结论 |
|---|---|
| 「已发 N 帧」**不增长** | **Windows 停发了** → 根因在采集侧，往下看 2️⃣ |
| 「已发 N 帧」在涨，但平板 0 fps | 平板解码侧的问题 → 看 MediaCodec 统计 |
| 「采集 0.3 ms」（正常是 40~70 ms） | 采集函数**立刻失败**了 → 采集目标有问题 |
| 「统计」里的 fps 和平板报的 fps 差很远 | 统计是**陈旧值**（已修），先重启代理 |
| 日志里有「采集失败：xxx」 | **采集为什么失败已经写出来了**（见 2️⃣） |

> 「实测码率」也是后来加的 —— 以前只看配置的码率会误判"码率够高"，
> 实际那个软件编码器是变码率，设定值和实际值能差好几倍。

### 2️⃣ 采集侧：为什么采不到画面

采集失败时日志会直接写明原因（`ScreenCapture.LastCaptureError`）：

| 日志 | 含义 |
|---|---|
| `采集失败：attach 到输入桌面失败: ...` | 线程切不到输入桌面（会话刚被销毁/重建） |
| `采集失败：GetDC(NULL) 返回 0（当前桌面: xxx）` | 线程挂在了一个已经失效的桌面上 |
| `采集失败：BitBlt 失败 err=5 ...` | 桌面没了/权限没了 |
| `采集失败：GetDIBits 读不到数据` | 位图和桌面不匹配（换了分辨率/换了桌面） |

采集目标切到了抓不到画面的窗口 —— 看这两行：

```
采集目标改为: Screen - 文件资源管理器 (1936×1048)
窗口「Screen - 文件资源管理器」连续 3 次采集失败，退回屏幕采集
```

**切过去又切回来**说明屏幕采集本身也不行 —— 往下看会话有没有变：

```
物理控制台会话（按窗口站名识别）= 1
```

会话号变了（比如 3 → 1）就说明**物理控制台会话被重建了**：
旧会话的桌面没了，采集当然失败。服务会把代理搬到新会话
（见 [②.4](#24-控制台会话被重建--服务卡在死会话里投屏永远起不来-2026-12-02-修复-)）。

> **控制台会话的号会变**：用户注销/重登、RDP 断开、系统重置会话，
> 都会让物理控制台会话换一个 id。实测见过 3 → 2 → 1。
> 判断"投的是不是物理控制台"要靠**窗口站名**，不能靠会话号。

### 2️⃣（续）采集目标被切到了抓不到画面的窗口

```
[16:54:50] 屏幕采集返回全黑（多半是远程桌面会话限制），自动改为抓取前台窗口
[16:54:50] 采集目标改为: Windows 登录 (1920×1080)   ← 就是这一步把链路打死的
```

**「Windows 登录」/「Windows 安全」/「Windows Hello」= 登录界面窗口，
在安全桌面上，抓过来是黑的 —— 绝不能作为采集目标。**

现在有三道防线：安全桌面判断（按输入桌面名）→ 拒绝登录界面窗口 →
窗口采集失败自动退回屏幕采集。详见 [②.3](#23-投屏一段时间后断链平板-fps-变-02026-12-02-修复-)。

### 3️⃣ 平板侧：看 MediaCodec 统计

```powershell
adb shell dumpsys media.codec | Select-String "Qin|DQin|Render|Drop|DQout"
```

| 观察到的 | 结论 |
|---|---|
| `Qin:0, DQout:N`（有缓冲） | 解码器活着但**没收到输入** → Windows 侧的问题 |
| `Qin` 一直有值、`Render:0` | 帧进来了但**没渲染** → 是不是被 `tooOld` 丢帧逻辑吃掉了 |
| 全是 0 | 解码器没起来 → 看 `H264Decoder` 的日志 |

平板端自己的日志：

```powershell
adb logcat -s H264Decoder ScreenLinkService
```

关键词：`解码器已启动` / `解码器 XXXms 没有输出，重建解码器` / `解码线程已 XXXms 没有推进`。

### 4️⃣ 服务侧：控制台会话有没有变

```powershell
Get-Content C:\ProgramData\ScreenLink\logs\screenlink-YYYYMMDD.log -Tail 40
qwinsta
```

日志里出现这两行，就是**控制台会话被重建**了（会话号变了）：

```
物理控制台会话（按窗口站名识别）= 2
物理控制台会话从 3 变成了 2，5 秒内不再变化才搬家（防抖动）
```

如果紧接着刷屏 `CreateProcessAsUser 失败: 5`，说明服务卡在旧会话上了 ——
现在的版本会自动搬家（见 [②.4](#24-控制台会话被重建--服务卡在死会话里投屏永远起不来-2026-12-02-修复-)）。

> **手动急救**：`Restart-Service ScreenLink` 就能立刻恢复。

## 复现诊断

`ScreenLink.Service` 内置了启动诊断矩阵。设置环境变量后重启服务即可：

```powershell
[Environment]::SetEnvironmentVariable("SCREENLINK_DIAG", "1", "Machine")
Restart-Service ScreenLink
Get-Content C:\ProgramData\ScreenLink\logs\screenlink-*.log -Tail 40
```

它会逐个尝试各种 `lpDesktop` / 创建标志组合，打印每个探针的退出码。

## 色深/色彩：limited range → full range + BT.709（2026-12-03）⭐

**症状**：用户反馈"清晰度/色深不如显示器"—— 画面发灰、亮部被削平、
渐变出现台阶（banding）。

**根因**（两个叠加的问题）：

### ① NV12 转换用的是 **BT.601 limited range**，白白浪费 36 级亮度

```csharp
// ❌ 旧代码：BT.601 limited（Y 只占 16~235）
Y  = (77R + 150G + 29B) >> 8 + 16;      // ← 把 +16 也算进移位里了！
Cb = ((-43R - 85G + 128B) >> 8) + 128;
Cr = ((128R - 107G - 21B) >> 8) + 128;

// ✅ 新代码：BT.709 full range（Y 占满 0~255）
Y  = ( 54R + 183G +  18B + 128) >> 8;   // ← +128 是**舍入**，在移位里面
Cb = ((-29R -  99G + 128B)      >> 8) + 128;   // ← +128 是**中心偏移**，在移位外面
Cr = ((128R - 116G -  12B)      >> 8) + 128;
```

GDI 抓屏拿到的是 **0~255 的 sRGB**，用 limited 会：
* 把亮部压到 235、暗部抬到 16 → **36 级亮度直接丢掉** → 渐变出台阶（= 色深浅）；
* 解码端若按 full 解读，又会把 16~235 拉开 → 暗部发灰、对比度低。

> ⚠️ **同一个公式里两个 +128 的位置不一样**：
> * Y 的 +128 是**舍入**（0.5/256）→ 在移位**里面**；
> * Cb/Cr 的 +128 是**中心偏移**（0.5 × 256）→ 必须在移位**外面**。
>
> 写错的后果：Cb 变成 ~1 而不是 ~129 → **整个画面发绿**（2026-12-03 真的踩了，
> 平板上整屏绿色）。这个坑日志里看不出来，只有"和已知颜色逐像素比"才能自动抓到。

### ② 编码器的媒体类型上**没有声明色彩信息**

不设 `MF_MT_VIDEO_NOMINAL_RANGE` / `MF_MT_YUV_MATRIX`，
编码器就**不会把色彩信息写进 SPS 的 VUI**，平板上的 MediaCodec 只能靠默认值猜
—— 猜错就是偏色/发灰。

现在（`H264Encoder.TrySelectTypes`）在**输入和输出**类型上都显式声明：

```csharp
inType .SetUINT32(MF_MF_MT_VIDEO_NOMINAL_RANGE, MF.MFNominalRange_0_255);   // 1 = 全范围
inType .SetUINT32(MF.MF_MT_YUV_MATRIX,        MF.MFVideoTransferMatrix_BT709); // 1 = BT.709
outType.SetUINT32(MF.MF_MT_VIDEO_NOMINAL_RANGE, MF.MFNominalRange_0_255);
outType.SetUINT32(MF.MF_MT_YUV_MATRIX,        MF.MFVideoTransferMatrix_BT709);
```

并且有**兜底**：万一编码器不认这两个属性导致 `SetInputType` 失败，
会自动去掉它们重试一次（宁可色彩不完美，也不能断流）。

代理日志里能看到协商结果：

```
[MF] 色彩信息已声明：全范围(0~255) + BT.709（解码端按同样规则还原）
[MF] 协商色彩: range=1 (1=0~255, 2=16~235), matrix=1 (1=BT709, 2=BT601)
```

### 实测效果（`MfTest.exe imgcmp`，源图 vs 平板截图逐像素比）

用 Windows 登录界面那张**平滑渐变**壁纸当测试图（最适合暴露色阶问题）：

| 区域 | 指标 | 改之前 | 改之后 |
|---|---|---|---|
| 左侧暗部渐变 | PSNR | 26.73 dB | **29.10 dB** |
| | 有符号偏差 | R +7.1 G +6.3 B +6.8 | **R −1.8 G −0.3 B +3.9** |
| 中部亮部渐变 | PSNR | 21.77 dB | **25.55 dB** |
| | 有符号偏差 | R +20.7 G +12.3 B +14.9 | **R +8.7 G −1.3 B −0.8** |

偏差从"整片同向偏移"变成 ~0 —— 也就是说**系统性的色阶/色彩错误被消掉了**，
剩下的差距全部来自放大插值和压缩（那是 4:2:0 + 8bit 的硬限制）。

### 防回归：颜色往返自检

`MfTest.exe nv12test` —— 造已知色块 → 走**生产代码** `BgraToNv12` → 用 BT.709
全范围逆变换转回 RGB → 和原图比。最大误差 ≤ 6 才算过。

```
✅ 纯红 最大误差 2   ✅ 纯绿 1   ✅ 纯蓝 2   ✅ 白 3   ✅ 黑 0
✅ 50%灰 0  ✅ 25%灰 0  ✅ 75%灰 3  ✅ 橙棕 5  ✅ 蓝紫 5
✅ 颜色往返正常（色度中心偏移、矩阵系数都对）
```

## 分辨率上限：它只是"上限"，不是"清晰度"（2026-12-03）

**问题**："默认分辨率是否只能支持这么高？"

**答案**：

| 问题 | 结论 |
|---|---|
| 现在推多少？ | **1920×1072** |
| 为什么？ | 源桌面就是 **1920×1080**（`1920×1080` 的物理分辨率），H.264 要求 16 对齐 → 1080 → 1072 |
| 是被上限卡住的吗？ | **不是**。上限是 2560×1440，没卡住；而且**采集端不做放大**（放大不会多出细节，只会白费码率和 CPU） |
| 想更清晰怎么办？ | ① 换更高分辨率的源桌面；② 平板端用「**1:1**」显示（1 像素对 1 像素，不插值） |

所以"分辨率上限"这个设置只对**更大的源桌面**有意义（2K/4K 屏）。
它现在可以在设置窗口里改：画质 → 分辨率上限（1080p / 2K / 4K / 不限制）。

### ⚠️ 顺带修掉一个真 bug：以前超过上限是**裁剪**，不是**缩放**

```csharp
// ❌ 旧代码：直接缩小采集矩形 → 只推左上角那一块，右边下边整个桌面都没了
if (maxWidth > 0 && width > maxWidth) { width = (int)(width * scale); ... }

// ✅ 新代码：按原始尺寸采集，最后用 box filter 缩放
byte[] bgra = _bgra;
bool needScale = outW != srcWidth;
if (needScale) bgra = ScaleBgra(_bgra, srcWidth, srcHeight, outW, outH);
```

`PrintWindow` 画进一个更小的 DC 也只是被**裁掉**，不会缩放 ——
所以窗口采集路径同样改成了"按窗口原始尺寸采集 → 自己缩放"。

box filter（面积平均）比双线性更抗锯齿，4K→1080p 这种大比例也不会出摩尔纹。

> 细节：**宽度没变、只是高度差几行**（1920×1080 → 1920×1072 的 16 对齐裁剪）
> 走的是**裁行**而不是缩放 —— 走 box filter 白白多花 **15 ms**（帧率从 18 掉到 15）。

## 任务栏常驻图标（2026-12-03）

### 需求
* 服务跑起来 → 任务栏**通知区**有个常驻图标；
* **双击** → 打开「设置 + 日志」；
* 关窗口 / 最小化 → **缩回通知区**，不是退出。

### 架构（踩过一次"两个图标"的坑）

```
服务 (Session 0)
  └─ 拉起 代理 (控制台会话, SYSTEM)
       └─ 拉起 设置窗口 ScreenLink.exe --tray   ← 托盘图标由**它**提供
            ├─ 单实例：第二个实例通知第一个"出来一下"，自己退出
            └─ X / 最小化 → 缩回通知区
```

一开始把托盘图标放在**代理**里，结果任务栏上会有两个图标
（代理一个、设置窗口一个），分不清谁是谁。
现在：**代理不建图标**，改成启动时拉起设置窗口（`--tray` = 只缩在通知区，不弹窗），
由设置窗口提供那个常驻图标。

### 关键实现

| 事项 | 做法 |
|---|---|
| 图标资源 | **嵌在程序集里**：`ScreenLink.Windows.Core/Assets/screenlink.ico`（多尺寸 16/24/32/48/64/256）+ `screenlink.png`（256×256）。不依赖磁盘上的文件，换发布目录也不会丢 |
| exe 图标 | `ScreenLink.Windows.csproj` 的 `<ApplicationIcon>` —— 任务栏按钮、Alt-Tab、资源管理器、开始菜单都用它 |
| 托盘图标 | `TrayIconImage.Load()`：用 `new Icon(stream, new Size(16,16))` 取 .ico 里**单独画好的 16×16 那一帧**（让系统自己缩会把细线糊掉） |
| 窗口图标 | `WindowIconSource.Load()`：WPF 的 `Window.Icon` 要 `BitmapSource`，所以从嵌入的 png 用 `BitmapDecoder` 解出来 |
| 关窗口不退出 | 必须拦在 `Window.Closing` 上（`e.Cancel = true` + `Hide()`），**不能**用 `Closed` —— `Closed` 时窗口已销毁，`StartupUri` 模式下进程会跟着退出 |
| 最小化也缩回去 | 覆写 `OnStateChanged`，`WindowState == Minimized` 时先恢复 `Normal` 再 `Hide()` |
| 单实例 | 命名互斥量 `Local\ScreenLink.Settings.Instance`（**第一个实例必须真的 `WaitOne` 拿到所有权**，否则第二个实例也认为自己是对的）；再用命名事件 `Local\ScreenLink.Settings.Show` 通知第一个实例显示窗口 |
| 代理不能有命令行窗口 | 代理改成 `WinExe`；服务拉起时加 `CREATE_NO_WINDOW` |

### 图标长什么样

图标由图像模型生成（纯色底），再用 `assets/IconForge` 抠成透明并导出各平台资源
（Windows 多尺寸 .ico + 安卓自适应图标/传统图标/通知栏剪影）。
详见 `assets/README.md`。

`MfTest.exe trayicon <输出png>` 可以把图标渲染成 PNG 肉眼看：

<img src="../android.png" width="64">

## Windows 设置窗口重做（2026-12-03）

原来的窗口"功能完整但太难看、太难用、看不懂"，这一轮整体重做：

| 改动 | 之前 | 之后 |
|---|---|---|
| 布局 | 三个 GroupBox 挤在左栏，状态在右窄条 | **卡片式**：顶栏（图标 + 状态胶囊 + 主按钮）/ 左「采集什么·画质·交互」/ 右「运行状态·设备·快捷操作」/ 下「运行日志」 |
| 状态 | 右栏一个小字 | **顶栏状态胶囊**（圆点 + 文字，按状态变绿/蓝/灰），一眼看出在不在投 |
| 主操作 | 藏在右栏底部 | **顶栏右上角**大按钮 |
| 日志 | 固定 150px 的小框 | 可拖动分隔条 + 标题行（复制 / 清空 / 打开日志目录）+ 等宽字体 |
| 说明 | 基本没有 | 每个设置下面都有一句话说明**它到底影响什么** |
| 控件 | 默认系统控件（ComboBox 白底浅字，深色界面里非常突兀） | 自绘深色 ComboBox / Slider / Button |

### 踩到的坑

* **日志区那一行不能用 `Height="Auto"`** —— 日志内容多高它就长多高，
  把上面的设置区挤没了。必须固定高度（或 `*` + MinHeight）。
* **ComboBox 的默认模板不吃 `Background`/`Foreground`** —— 系统 chrome 仍然是白的，
  必须自己写 `ControlTemplate`（下拉列表也要给 `ComboBoxItem` 写模板）。
* **单实例的互斥量**：第一个实例 `new Mutex(true, name)` 之后必须真的拿到所有权
  （`WaitOne(0)`），否则第二个实例也会 `WaitOne` 成功 → 两个实例都活着。

## 抓屏/编码耗时拆解（2026-12-03 复测）

```
统计: 18.0 fps @ 1920x1072 | 采集 40.3 ms, 编码 1.5 ms, 发送 0.2 ms
      采集拆解: BitBlt 28.5 + GetDIBits 0.9 + 缩放 0.0 + 转换 6.0 + 锐化 4.8 ms
```

新增的「缩放」一段在本机是 **0.0 ms**（1080p 源不需要缩放），
但一旦源大于上限就会变成实打实的开销 —— 这也说明**分辨率上限该按源桌面来设**。
## 显示平板**名字**而不是序列号（2026-12-03）

**问题**：界面上只有 "30481af8" 这种序列号 —— 一台机器插了两台平板就分不清是哪台。

**名字有三个来源，按可靠程度排**：

| 来源 | 例子 | 说明 |
|---|---|---|
| `settings get global device_name` | "Xiaomi Pad 6S Pro 12.4" | 用户在「设置 → 关于本机 → 设备名称」里改的名字 —— **最准**，用户自己起的名（"工位机平板"） |
| `getprop ro.product.marketname` | "Xiaomi Pad 6S Pro 12.4" | 出厂商品名 |
| `getprop ro.product.model` | "24018RPACC" | 型号代码（最差，但总比序列号强） |
| adb 序列号 | "30481af8" | 兜底 |

**两条链路**（互相补充）：

1. **adb 查询**（`AdbTunnel.ListDevicesWithNamesAsync`）——
   一次 `adb shell` 把三个属性一起拿完（一次往返，别查三次）。
   *还没连上*时就能显示名字。
2. **平板自己报**（协议里的 DeviceInfo）——
   平板端 `buildDeviceName()` 改成优先用
   `Settings.Global.DEVICE_NAME`，其次 `ro.product.marketname`，
   最后才是 `Build.MODEL + 厂商`。
   ⚠️ 别只用 `Build.MODEL` —— 小米上它是型号代码（"24018RPACC"），用户认不出来。

Windows 端 `LinkSessionRunner.TabletDisplayName` = 平板自报的优先，adb 的兜底。

### 界面上的用法

* **设备**卡片：大字显示名字，副标题显示「型号 · 序列号」备查；
* 多台平板时额外出现一个下拉框（只有一台时**不显示**，免得重复）；
* **运行状态**里单独一行「平板」，不和帧率混在一起；
* 代理日志也从「检测到设备: 30481af8」变成
  「检测到设备: Xiaomi Pad 6S Pro 12.4（30481af8）」。

## 实时状态：代理写 health 文件，设置窗口读（2026-12-03）

**问题**：推流是**代理**（服务拉起的进程）在做，设置窗口自己的 runner 是空的 ——
右边一排都是"—"，用户根本看不出投屏有没有在跑。

**做法**：代理每 10 秒把统计写进 `%ProgramData%\ScreenLink\agent-health.txt`
（`SessionCatalog.WriteHealth`），设置窗口每 2 秒读一次：

```json
{
  "SessionId": 4,  "HasFrames": true,  "Fps": 18,
  "Width": 1920,   "Height": 1072,
  "Encoder": "Microsoft H.264 Encoder (软件)",
  "FramesSent": 2854,
  "DeviceName": "Xiaomi Pad 6S Pro 12.4"
}
```

于是窗口里能实时显示：推流分辨率、帧率、编码器、已发送帧数、平板名字 ——
**不管推流是窗口自己做的还是代理做的**。

## 采集源控件按需显示（2026-12-03 UX）

原来三个选项下面**永远**摆着窗口下拉框 + 区域坐标输入框，
用户根本不知道该填哪一组。现在：

* 选「某个窗口」→ 才显示窗口下拉框；
* 选「一块区域」→ 才显示 X/Y/宽/高；
* 选「整个桌面」→ 下面什么都不显示。

## 其它 UX 细节

* 设备卡片：**只有一台设备时不再显示下拉框**（名字已经在大字那里了）；
* 右栏也套上 ScrollViewer（之前卡片多了会被裁掉）；
* 「运行状态」里的「平板端」拆成「平板」+「帧率」两行，一行只放一件事。
## 编码器能调吗？（2026-12-03 实测结论）

**问：能调整编码器吗？** —— 实测答案如下（`MfTest.exe encopts`）。

### 本机（Intel N150 工位机）的实际情况

```
=== 硬件编码器：8 个 ===
  - 8 个都**不支持 H.264**（输出类型为空）
=== 软件编码器：7 个 ===
  - Microsoft H.264 Encoder (软件)
      ❌ 不支持 ICodecAPI（QueryInterface 0x80004002 E_NOINTERFACE）
```

结论：

| 想要调的 | 微软软件编码器 | 硬件编码器（QSV/NVENC/AMF） |
|---|---|---|
| 码率控制方式（CBR/VBR/**ICQ**） | ❌ 不支持 | ✅ |
| 目标码率 | ⚠️ 只能给个"目标值"（`MF_MT_AVG_BITRATE`），**实际码率由内容决定** | ✅ 真的生效 |
| QP / ICQ 质量值 | ❌ | ✅ |
| GOP 长度（关键帧间隔） | ❌ | ✅ |
| Profile（Baseline/Main/High） | ❌ | ✅ |

所以在**这台机器**上，"码率 24 Mbps"那个滑块基本是摆设（实测设定 24 → 实际 4.5 Mbps，
因为编码器是内容驱动的）。要真正控制画质，得换到**有硬件编码器**的机器
（带核显/独显的桌面机），那时候 QSV/NVENC 都实现 ICodecAPI。

### 已经做好的准备（换机器就能用）

* `ICodecApi` 封装（`Core/Media/ICodecApi.cs`）——按 vtable 调 COM，
  支持 `RateControlMode` / `MeanBitRate` / `QP` / `MaxKeyframeDistance` / `VideoProfile`；
* `H264Encoder.Preference`：`software`（默认）/ `hardware`（硬件优先，没有就退回软件）；
* `H264Encoder.Tuning`：码率控制方式 + 码率 + ICQ 质量 + GOP；
* 设置窗口「画质 → 编码器」两个下拉框（编码器 / 码率控制方式），
  并**如实告诉用户**这个组合到底能不能调：

  > 微软软件编码器不支持 ICodecAPI —— 码率控制/QP/GOP 设了也没用，实际码率由画面内容决定。

* 代理日志会写清楚当前编码器的能力：

  ```
  [MF] Microsoft H.264 Encoder (软件) 不支持 ICodecAPI —— 码率/QP/GOP 调不了，
       只能靠 MF_MT_AVG_BITRATE 给个目标值（实际码率由内容决定）
  编码器就绪: Microsoft H.264 Encoder (软件) 1920x1072@30（不支持 ICodecAPI，码率由内容决定）
  ```

* 改了编码器相关参数 → **重建编码器**（参数是创建时固化的，改属性不生效）。

## 触摸点击在登录界面上无效 —— SAS 过滤器（2026-12-03 实测定位）

**现象**：平板上能"点"，但 Windows 登录界面上**点了没反应**。

**实测过程**：让平板点登录界面右下角的「电源」按钮，然后对比点前点后的采集帧：

* 点**后**的画面里，电源按钮出现了**悬停高亮 + "电源" 提示气泡**
  → 说明**鼠标移动事件送到了**；
* 但**菜单没弹出来** → 说明**按键（Down/Up）被丢掉了**。

`SendInput` 的返回值是"成功"（事件确实进了输入队列），但**安全桌面上的 SAS 过滤器
会丢掉注入的鼠标按键**（键盘同理）。

⇒ **注入的鼠标点击在 Windows 登录界面（安全桌面）上无效**，
只有**虚拟 HID 驱动**（真·硬件级输入，SAS 过滤器认不出来）才行。

而虚拟 HID 的 root 设备节点还没建出来（`pnputil /add-driver /install` 只装驱动包，
不创建设备；`pnputil /scan-devices` 也不行）→ 目前只能退回 SendInput → 登录界面上点不动。

**结论**：等 Windows **重启一次**（root 枚举器开机时会创建 `root\ScreenLinkVirtualHid`），
虚拟 HID 生效后，登录界面上的点击和键盘就都能用了。

## 配置文件是唯一数据源（2026-12-03）

原则：**所有数据都在目录里的文件里，界面只是它的一个视图**。

```
%ProgramData%\ScreenLink\screenlink.json    ← 设置（服务/代理/界面 读写的同一个文件）
%ProgramData%\ScreenLink\agent-health.txt   ← 代理的实时状态（帧率/分辨率/编码器/平板名）
%ProgramData%\ScreenLink\logs\*.log         ← 日志
```

* 界面**每次打开都重新读**一遍（`ReloadOptionsFromDisk`）→ 显示的一定是磁盘上的最新状态；
* 界面上改了就**写回同一个文件**（`SaveOptionsToDisk`）；
* 代理**每 10 秒重读**同一个文件 → 用户改完立刻生效，不用重启服务
  （改了编码器参数会重建编码器）。

## 托盘图标放在「活动会话」（2026-12-03）

**问题**：图标建出来了但**看不见**。

**原因**：托盘图标必须挂在 **explorer.exe 的通知区**上，而 explorer 只存在于
**有用户登录的会话**里。本机实测：

| 会话 | 状态 | explorer | 任务栏 |
|---|---|---|---|
| 4（console） | Conn（停在**登录界面**） | ❌ 没有 | ❌ 没有通知区 |
| 1（rdp-tcp#0） | **Active**（Administrator 已登录） | ✅ 有 | ✅ 有 |

代理守的是**物理控制台会话**（投的必须是物理显示器上的画面），
但那个会话停在登录界面 → **那儿根本没有通知区**，图标建了也显示不出来。

**改法**：
* **推流**留在物理控制台会话（不变）；
* **托盘图标**由**服务**放到「**当前活动、且有人登录**」的会话
  （`SessionAgentManager.EnsureControlPanel` → `TryGetActiveSession`，
  优先 `State == Active` 且有用户令牌）；
* 会话切换时图标跟着搬（旧会话里的那个进程被换掉）。

验证：`HKCU\Control Panel\NotifyIconSettings` 里能看到
`{6D809377-...}\ScreenLink\ScreenLink.exe` ✅。
### 界面上的提示（别让人对着没反应的界面猜）

代理把「当前在安全桌面吗」「虚拟 HID 驱动可用吗」写进 health 文件，
设置窗口读到就在「运行状态」顶上显示一条橙色警告：

> ⚠ **停在 Windows 登录界面，点不动**
> Windows 的 SAS 过滤器会丢掉注入的鼠标按键（鼠标能移动、点不动）。
> 要能点登录界面需要虚拟 HID 驱动 —— 重启一次 Windows 让驱动生效即可。

这样用户一眼就知道"不是我程序坏了，是 Windows 安全机制挡的"。

### 附带发现：SAS 过滤器只丢**按键**，不丢**移动**

实测（点登录界面的电源按钮，对比点前点后的采集帧）：

* 点**后**的画面里，电源按钮出现**悬停高亮 + 提示气泡** → 鼠标移动送到了；
* 但菜单**没弹出来** → 按键（Down/Up）被丢了。

而且 `SendInput` 的返回值是"成功"（事件确实进了输入队列）——
所以**不能只看返回值判断注入是否生效**，必须看画面。
## 帧率：18 → 25 fps（2026-12-03）⭐

**问题**："fps 始终在平板只能到 18，能否到 30？感觉有点闪。"

### 先量清楚瓶颈在哪（`--capbench`，在**真正采集的那个会话**里跑）

代理加了个 `--capbench` 开关（也会认 `%ProgramData%\ScreenLink\capbench.flag`），
因为**必须在控制台会话里量**（在 RDP 会话里量到的 BitBlt 全是失败的 —— 那边没有真正的屏幕 DC）。

```
虚拟屏幕: 1920×1080    显示设备: DISPLAY1 1920x1080 [主]
1) BitBlt 整屏 1920×1080          : 33.8 ms   ← 大头
2) BitBlt 小区域 480×270（1/16 面积）: 16.9 ms
3) BitBlt 整屏（不带 CAPTUREBLT）  : 33.9 ms
4) GetDIBits（像素进托管数组）      :  2.1 ms
5) BGRA→NV12 转换                   :  6.5 ms
6) 预锐化                           : 14.8 ms
7a) GetDIBits 直接取屏幕 DC        : 取不到（0/40 成功）
7b) BitBlt 到 16 位 DIB            : 34.0 ms   ← 不是位深的问题
7c) 连续两次 BitBlt（每次）          : 67.6 ms   ← 不是"等下一帧"，是实打实的工作量
7d) **两线程并行 BitBlt（每帧摊到）: 17.1 ms** ← **并行有效！**
```

关键结论：

* 读屏这份开销**不是被显卡串行化的** → 可以用多个线程做；
* 但**一帧要 33 ms**，光读屏就锁死了 29 fps。

### 做法：多个采集线程**错开时间**各读各的

```
线程 A：  BitBlt(33ms) ──► 转换+锐化 ──► 帧(t=0)
线程 B：       BitBlt(33ms) ──► 转换+锐化 ──► 帧(t=16)
线程 A：            BitBlt(33ms) ──► 帧(t=32)
```

错开是关键 —— 两个线程**同时**读只会拿到同一时刻的两份画面（时间分辨率没变）；
错开半个帧间隔才是真正的不同时刻。

### 踩过的坑（都是自己踩的）

| 坑 | 现象 | 原因 |
|---|---|---|
| 转换放**另一个线程** | 转换耗时 11 ms → **36 ms** | 8 MB 的 BGRA 要从别的核的缓存拉过来，还抢内存带宽 |
| 每帧 `new byte[3MB]` | 帧率 25 → **8 fps** | LOH 分配 → 频繁 gen2 GC（必须用**缓冲池**） |
| BGRA 缓冲交替时 `ReadPixels` 仍写死 `_bgra` | **画面闪屏** | 交出去的那块缓冲根本没内容 → 转换出的是垃圾 |
| 限速时按**转换耗时**算 | 帧率 20 → **12 fps** | 少算了抓屏的 45 ms → 每帧多睡 28 ms |
| 每帧 `GetDC(NULL)` | 每帧多几十毫秒 | 屏幕 DC 要**缓存**（失效时再取） |
| `GetDIBits` 拷 8 MB | 多线程时涨到 20~40 ms | 直接从 **DIB 的像素内存**转（省掉 16 MB 的搬运） |

### 最终结果

| 采集线程数 | 实测帧率 |
|---|---|
| 1 | 20~24 fps |
| **2（默认）** | **23~26 fps** |
| 3 | 23~24 fps（三个线程抢带宽，反而略降） |

配置项：`CaptureThreads`（1~4，默认 2）。

### 为什么还是到不了 30

读屏耗时在 **32~92 ms** 之间大幅波动（这是"闪"的真正来源）——
这是控制台会话**停在登录界面**（安全桌面，没有 DWM 合成）导致的读回开销。

⇒ **登录进桌面之后**（不再是登录界面），读屏走的是 DWM 合成路径，
应该会快得多 —— 这也是 `tools/enable-console-autologon.ps1` 存在的意义：
让控制台会话开机自动登录，平板直接看到桌面（而不是登录界面）。

⇒ 另一条路：**重启一次**，虚拟 HID 驱动生效 → 登录界面上也能点（不再依赖 SAS）。
## 平板 App 的设置面板改成横屏宽版（2026-12-03）

**问题**：齿轮弹出来的设置面板是**手机版**——300dp 宽、一长条单列，
在平板横屏上既难扫读又难点（每个选项之间要滚很久）。

**改法**（和 PC 上的设置窗口一个思路）：

```
┌────────────────────────────────────┬──────────────────┐
│ 投屏                               │ 退出程序          │
│   触摸回传              [开关]      │   [完全退出]      │
│   原始分辨率            [开关]      │ ─────────────     │
│   中文由 Windows 组合   [开关]      │ 关于              │
│ 交互与显示                         │   说明…           │
│   屏幕常亮                [开关]     │   提示：画面发虚…  │
│   显示连接信息          [开关]      │                  │
│ 系统操作                           │                  │
│   [发送 Ctrl+Alt+Del]               │                  │
│   [远程登录 Windows]                │                  │
│ 投屏会话                           │                  │
│   ● 会话 2 ·（控制台）              │                  │
└────────────────────────────────────┴──────────────────┘
```

* 面板宽度 **760dp**（平板横屏 1219dp 宽，占 62%）；
* **两列**：左边是常用设置，右边是退出这类低频操作 + 说明；
* 每个选项一行：**左边标题 + 说明，右边开关**（不再是竖着堆）；
* 背景改成不透明（`#FA2A2D33`）—— 原来半透明，画面透上来字都看不清了。

配套改动：
* 应用锁横屏：`screenOrientation="fullSensor"` → **`"sensorLandscape"`**（跟重力翻转）；
* 补 `configChanges`，旋转时**不重建 Activity**（不会闪一下）；
* 桌面图标换成 `android.png`（当时是 712×500 裁成居中 500×500 正方形；
  2026-12-04 已换成新的多尺寸图标，见 `assets/README.md`）。

### 踩到的坑：改了一半导致启动即崩

把齿轮在 `MainActivity.kt` 里从 `ImageButton` 改成 `Button`，但布局又改回了
`ImageButton` → `ClassCastException: android.widget.ImageButton cannot be cast to
android.widget.Button` → **一打开就崩、不断重启**。

⇒ 改控件类型要**布局 + 代码一起改**，否则就是这种"启动即崩"。

## CPU 占用（2026-12-03）

一开始系统 CPU 97%，查下来：

| 进程 | 占 4 核 | 说明 |
|---|---|---|
| 我遗留的两个日志搜索进程 | **43%** | 在读几百 MB 的 `setupapi.dev.log`（Unicode）—— 已杀掉 |
| ScreenLink.Agent | 33% | 真正的开销 |

代理那 33%（1.3 个核）花在哪：**GDI 读屏**（BitBlt）在安全桌面上是软件路径，
1920×1080 一次要 33 ms，属于 CPU 密集型操作。

实测的取舍：

| 采集线程 | 代理 CPU（单核） | 帧率 |
|---|---|---|
| 1 | 90% | 19 fps |
| **2（默认）** | **120%** | **26 fps** |
| 3 | 120% | 26 fps（没好处） |

另外加了一条：**没在推流就别读屏**（`Paused`）——
采集线程是常驻的，不暂停的话没人看的时候也在满负荷读屏（白白 1.3 个核）。
## 平板端「填满」模式（2026-12-03）

**问题**：平板上画面上下各有一条 ~168 px 的黑边。

**为什么**：平板是 **3:2**（3048×2032），Windows 画面是 **16:9**（1920×1072）。
等比铺满宽度 → 3048×1702 → 上下各剩 (2032−1702)/2 = **165 px** 黑边（各占 8%）。
这是宽高比不一致的必然结果 —— 除非裁剪或拉伸。

**做法**：加一个「填满」开关（顶栏按钮 + 设置面板开关）：

| 模式 | 行为 | 代价 |
|---|---|---|
| 适应（默认） | 完整显示，上下留黑边 | 无（不丢内容） |
| **填满** | 放大到盖住屏幕高度，多出来的**左右**裁掉 | 左右各裁 ~16% 宽度 |
| 1:1 | 原始像素，不放大 | 四周黑边更多，但文字最锐 |

实测（平板截图逐行找非黑区域）：

| 模式 | 上黑边 | 下黑边 |
|---|---|---|
| 适应 | 168 px | 168 px |
| **填满** | **0 px** | **4 px** |

实现：`VideoGeometry.contentRect(..., native, fill)` 加一个 `fill` 参数 ——
放大到 `max(容器宽/视频宽, 容器高/视频高)`，超出部分由父容器裁掉。
触摸坐标换算不受影响（`normalize` 用的是内容矩形，裁掉的部分本来就点不到）。

## 虚拟 HID 驱动的签名（2026-12-03 折腾了一整天）

驱动一直加载失败，报错信息**极具误导性**：

* 代码完整性日志：`file hash could not be found on the system`（看着像"没签名"）；
* `signtool verify`：`A certificate's basic constraint extension has not been observed.`
  （看着像"证书结构不对"）。

真正的原因是**证书结构**，一共踩了三个坑：

| 坑 | 现象 | 根因 |
|---|---|---|
| 一张自签名证书直接签驱动 | `basic constraint extension has not been observed` | 叶子证书是 **CA=true** —— 代码签名策略不接受 CA 当叶子 |
| 叶子 CA=false 但自己签 | `file hash could not be found on the system` | 建不出信任链（没有能当信任锚的根） |
| 根 CA=true 但基本约束**没标记 critical** | 链还是建不起来 | RFC 5280 要求 CA 证书的基本约束必须标记为 critical |

**正确配方（两级）**：

```
根证书（CA=true + critical，装进「受信任的根证书颁发机构」）
  └─ 签发者证书（CA=false + critical，EKU=代码签名，DigitalSignature）→ 签 .sys
```

另一个坑：**`.NET Framework`（PowerShell 5.1）的 `CertificateRequest.Create()` 返回的证书不带私钥**
→ 导出的 PFX 里没有私钥 → `signtool` 报
"No certificates were found that met all the given criteria"。
`.NET 8` 有 `CopyWithPrivateKey()` 能正确挂上私钥 ——
所以证书生成改由 `MfTest.exe cert`（.NET 8）来做。

> **历史记录（已废弃）**：2026-12-04 时发现"别自己调 SetupAPI 建 root 设备 ——
> Windows 11 build 26300 一律返回 `0xE0000205`（类未知）。用 WDK 自带的 `devcon.exe` 一次就成功：
> `devcon install ScreenLinkVirtualHid.inf root\ScreenLinkVirtualHid`。"
> 现在**不再依赖 devcon**（非系统自带、再分发授权受限、绿色版里也没有），
> 并且上面的 `0xE0000205` 结论后来被推翻 —— 真正原因是 `SetupDiCreateDeviceInfo`
> 的 `DeviceName` 参数必须是 INF 里的 ClassName，不是硬件 ID；参数错位时报
> `0xE0000201 ERROR_DEVINST_ALREADY_EXISTS`（极具误导性）。
> 现在由 `VirtualHidDriverInstaller` 自己走 `DIF_REGISTERDEVICE` +
> `UpdateDriverForPlugAndPlayDevices` 两步建 `Root\ScreenLinkHid`，见 AGENTS.md 第五节。

> 同样是历史问题：Windows 11 24H2+ 拒绝 2021-07-29 之后新签发的自签名**内核**驱动
> （除非开 `bcdedit /set testsigning on`）—— 这正是放弃内核驱动、改走 UMDF 用户态的原因之一。

### `SP_DEVINFO_DATA` 的坑

自己写 `SetupDiCreateDeviceInfo` 时，结构体里的 GUID **不能**用 `IntPtr`：

```csharp
// ❌ IntPtr 是 8 字节对齐 → 编译器在 cbSize 后面插 4 字节填充
//    → GUID 落到偏移 8（应该是 4）→ 系统读到乱码的类 GUID
public struct SP_DEVINFO_DATA { public int cbSize; public IntPtr ClassGuid; ... }

// ✅ 用 16 字节的 Guid（或 byte[16]）
public struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; ... }
```
---

## 网络模式（WiFi / 局域网）—— 2026-12-04

### 两种链路，两个开关

| 模式 | 平板端行为 | Windows 端 |
|---|---|---|
| **USB（默认）** | `bind(127.0.0.1:50000)`，**局域网里谁都连不进来** | `adb forward` → 连 `127.0.0.1:<隧道端口>` |
| **网络** | `bind(0.0.0.0:50000)` + UDP 50001 自动发现 | UDP 广播发现 → 直连平板 IP:5000 |

协议本身**完全一样**（都是平板 listen、Windows 当 TCP 客户端），
所以切换模式不需要重新握手，也不影响输入回传。

**默认 USB 是刻意的安全选择**：这个端口能远程操控 Windows，
暴露在公共 WiFi 上等于把机器交出去。USB 模式下端口只对回环开放。

### 为什么平板端要有开关，而不是一直 0.0.0.0

Windows 端 `LinkMode` 只能决定"我去连谁"，**不能决定平板让不让连**。
如果平板一直绑 0.0.0.0，那"我选了 USB 模式"也只是自己不去连而已，
端口依然对整个局域网敞开。所以开关必须在平板侧。

### 自动发现协议（UDP，单包往返）

```
Windows → 广播 255.255.255.255:50001 + 每块网卡的定向广播
    SCREENLINK-DISCOVER/1\n
平板 → 单播回源地址
    SCREENLINK-HERE/1\nname=<设备名>\nscreenlink=50000\n
```

* 用**纯文本**而不是二进制：出问题时能直接用抓包工具看懂。
* **不用 mDNS/NsdManager**：MIUI 的「网络助手」会把注册的服务压掉不广播，
  且 `.local` 在部分路由器上要解析 5 秒以上；自建 UDP 200 ms 一个来回。
* **必须持有 `MulticastLock`**：Android 的 WiFi 驱动默认丢弃广播/组播包，
  没有锁 `receive()` 永远不返回（`CHANGE_WIFI_MULTICAST_STATE` 权限 + 锁）。
* 只发 `255.255.255.255` 在不少家用路由器上会被丢掉，
  所以本机每块网卡的**定向广播地址**也要发一遍。

### 广播失效时：手动连接

路由器开了「客户端隔离」/ 跨网段 / 企业网禁广播时，广播收不到回应。
这时有三条路（都已实现并实测）：

1. Windows 设置窗口 →「连接方式」→ 填「平板地址」（旁边的「自动发现」按钮可扫一次）；
2. 配置文件 `screenlink.json` 的 `WifiHost`；
3. 平板设置面板右下角直接显示本机 IP（`ConnectivityManager` 的默认网络，
   不会把 VPN/移动数据/虚拟网卡混进来）。

填了地址就**跳过广播**直接连，并立刻探测端口通不通给出反馈。

### 实测结果（小米平板 6S Pro 12.4，WiFi 6E / 11be，2882 Mbps，RSSI -33）

| 项目 | USB | WiFi |
|---|---|---|
| 帧率 | 30 fps | 29~30 fps |
| 链路往返 RTT | 9~13 ms | 9~31 ms |
| 平板侧看到的来源 | `/127.0.0.1:xxxxx` | `/192.168.31.193:xxxxx` |

### 踩过的坑

* **切换模式后没重绑**：只 `close(serverSocket)` 不够 ——
  `accept()` 早就返回了，线程正卡在 `handleSession` 里读码流，
  关监听 socket 对已建立的连接毫无影响。必须**把当前会话也掐掉**，
  `handleSession` 返回后循环才会走到下一轮重新 bind。
* **`RestartLink()` 的副作用被当成故障**：改链路配置时主动断开，
  推流循环抛 `链路已断开`，日志里会报成"连接失败"。加了 `_restartRequested`
  标记，各处 catch 消费掉，改为提示"连接方式已变更，正在重新连接"。
* **USB 模式与网络模式互斥**：网络模式下 `0.0.0.0` 包含回环，
  所以 adb forward 仍然能用 —— 两个模式可以共存，不用强制二选一。

---

## 虚拟 HID 驱动加载失败（487 / 0xC000026C）—— 2026-12-04 定位（旧内核路线，已绕开）

> ⚠️ 这是**已废弃的内核驱动路线**的排查记录，保留作历史。
> 根因是本机 HVCI（内存完整性）= 1，test-signed 内核镜像在 `MiVerifyImageHeader`
> 就被拒，压根不进 `DriverEntry` —— 内核路线在这台机器上无解。
> **现在的解法**：改走 UMDF 用户态 HID miniport（`MsHidUmdf.sys` + 我们的 DLL），
> HVCI 管不到用户态驱动，已端到端跑通（见 AGENTS.md 第五节）。

当时的排查过程：已排除签名（`signtool verify /pa` → 0 错误，无 CodeIntegrity 事件）、
Secure Boot（关）、测试签名模式、KMDF 版本（1.33 与 1.35 都试过）、
VHF 依赖（**不含 VHF 的最小 KMDF 驱动同样 487**）、用户态 DLL 混入
（导入表只有 `ntoskrnl.exe` + `WDFLDR.SYS`）、`sc start` 误测 PnP 驱动
（`pnputil /restart-device` 同样失败）。

**结论：不是驱动代码/依赖/版本/签名问题，而是 PE 镜像本身不被内核接受**
（`MmLoadSystemImage` → `MiVerifyImageHeader` 阶段就没过，还没到 `DriverEntry`）。

最可疑的证据：用 MinGW/LLD 生成的镜像里有这几个节，

```
_guard_c   特性 0x00000000
_guard_d   特性 0x00000000
.retplne   特性 0x00000000
memset_    特性 0x00000000
```

节区特性为 **0**（既不可读也不可执行）。内核校验节区属性时会直接拒绝，
这正是 487 的典型成因。

**下一步实验**：把这些节的特性改成可读可执行（`IMAGE_SCN_MEM_READ`），
或者干脆不生成（链接时去掉 CFG 相关节），再装一次看是否还报 487。
如果仍然失败，就该放弃 MinGW，改用 MSVC + WDK 工具链（`cl.exe`/`link.exe`）
编译 —— 内核对 MSVC 产出的 PE 格式最挑剔，绕开它比修它更省时间。