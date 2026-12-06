# 安装 ScreenLink 为 Windows 服务（需要管理员权限）。
#
# 做什么：
#   1. 发布 ScreenLink.Service 与 ScreenLink.Agent 到 C:\Program Files\ScreenLink
#   2. 附带 adb.exe（platform-tools）
#   3. 注册为 Windows 服务（自动启动、失败重启）
#   4. 写入默认配置 %ProgramData%\ScreenLink\screenlink.json
#   5. 启动服务
#
# 用法：powershell -ExecutionPolicy Bypass -File tools\install-service.ps1
#       powershell -ExecutionPolicy Bypass -File tools\install-service.ps1 -Rid win-arm64
#
# ⚠️ 目标架构是**参数**，不是写死的 win-x64：
#    Snapdragon 那类 ARM64 Windows 机器上必须发 win-arm64 的产物
#    （自包含单文件 + 同一个 .exe 名，两个架构可以各装各的）。

param(
    # 不传就按当前系统的架构来
    [string] $Rid = ''
)

$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$installDir = "$env:ProgramFiles\ScreenLink"
$configDir = "$env:ProgramData\ScreenLink"
$serviceName = 'ScreenLink'

if (-not $Rid) {
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    switch ($arch) {
        'Arm64' { $Rid = 'win-arm64' }
        'X86'   { $Rid = 'win-x86' }
        default { $Rid = 'win-x64' }
    }
}
Write-Host "[*] 目标架构: $Rid" -ForegroundColor Cyan

function Step($msg) { Write-Host "[*] $msg" -ForegroundColor Cyan }
function Ok($msg) { Write-Host "[OK] $msg" -ForegroundColor Green }
function Warn($msg) { Write-Host "[!] $msg" -ForegroundColor Yellow }

# --- 管理员检查 ---
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "需要管理员权限。请以管理员身份运行 PowerShell。"
}

Step "停止并删除已存在的服务"
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $serviceName | Out-Null
    Start-Sleep -Seconds 2
}

# 必须等服务进程**真正退出**再发布：
# Stop-Service 返回时进程可能还在收尾，exe 仍被锁着，
# 会出现 "UnauthorizedAccessException: Access to ... ScreenLink.Service.exe is denied"，
# 导致 publish 失败、装上去的还是旧版本。
$waited = 0
while ((Get-Process -Name 'ScreenLink.Service' -ErrorAction SilentlyContinue) -and $waited -lt 20) {
    Start-Sleep -Milliseconds 500
    $waited++
}
if (Get-Process -Name 'ScreenLink.Service' -ErrorAction SilentlyContinue) {
    Write-Host "[*] 服务进程未退出，强制结束" -ForegroundColor Yellow
    Get-Process -Name 'ScreenLink.Service' -ErrorAction SilentlyContinue |
        ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 2
}

# 清掉旧程序目录，避免 dotnet publish 因文件被占用而复用旧产物
# 注意：必须先结束残留的 Agent / Service 进程，否则 exe 被占用会导致发布失败
Get-Process -Name 'ScreenLink.Agent', 'ScreenLink.Service' -ErrorAction SilentlyContinue |
    ForEach-Object {
        Write-Host "[*] 结束残留进程 $($_.ProcessName) (PID $($_.Id))" -ForegroundColor DarkGray
        Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
    }

# adb 服务端会锁住 adb.exe，复制前先停掉。
# 注意：USB 链路不稳定时 `adb kill-server` 可能一直挂着，
# 所以放到后台跑并加超时，绝不能让它阻塞整个安装。
$oldAdb = "$installDir\tools\platform-tools\adb.exe"
if (Test-Path $oldAdb) {
    $job = Start-Job -ScriptBlock {
        param($adb) & $adb kill-server 2>&1 | Out-Null
    } -ArgumentList $oldAdb
    if (-not (Wait-Job $job -Timeout 8)) {
        Write-Host "[*] adb kill-server 超时，直接杀进程" -ForegroundColor DarkGray
        Stop-Job $job -ErrorAction SilentlyContinue
    }
    Remove-Job $job -Force -ErrorAction SilentlyContinue
}
Get-Process -Name 'adb' -ErrorAction SilentlyContinue |
    ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
Start-Sleep -Seconds 1

if (Test-Path $installDir) {
    Remove-Item -Recurse -Force $installDir -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

Step "发布 ScreenLink.Service"
& dotnet publish "$root\windows\ScreenLink.Service\ScreenLink.Service.csproj" `
    -c Release -r $Rid --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o "$installDir" -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "发布 ScreenLink.Service 失败（exit=$LASTEXITCODE）" }
Write-Host "[OK] ScreenLink.Service 已发布（$((Get-Item "$installDir\ScreenLink.Service.exe").LastWriteTime)）" -ForegroundColor DarkGray

Step "发布 ScreenLink.Agent"
& dotnet publish "$root\windows\ScreenLink.Agent\ScreenLink.Agent.csproj" `
    -c Release -r $Rid --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o "$installDir" -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "发布 ScreenLink.Agent 失败" }

Step "发布 ScreenLink 设置窗口（托盘图标双击会拉起它）"
# 代理的托盘图标双击 → 拉起这个界面程序（设置 + 日志）。
# 它没部署的话，双击就只会打开日志目录。
& dotnet publish "$root\windows\ScreenLink.Windows\ScreenLink.Windows.csproj" `
    -c Release -r $Rid --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o "$installDir" -v q --nologo
if ($LASTEXITCODE -ne 0) { Write-Warn "发布 ScreenLink 设置窗口失败（托盘双击将改为打开日志目录）" }

Step "复制应用图标 screenlink.ico"
# 快捷方式图标用多尺寸 .ico（16/24/32/48/64/256），
# 资源管理器、任务栏、开始菜单都会自动挑合适的尺寸。
# 托盘图标本身是**嵌在程序集里**的（不依赖这个文件），
# 但快捷方式图标要一个磁盘上的 .ico。
$iconSrc = "$root\windows\ScreenLink.Windows.Core\Assets\screenlink.ico"
if (Test-Path $iconSrc) {
    Copy-Item $iconSrc "$installDir\screenlink.ico" -Force
    Write-Host "[OK] screenlink.ico 已复制（快捷方式图标）" -ForegroundColor DarkGray
} else {
    Warn "找不到 screenlink.ico，快捷方式将用默认图标"
}

Step "编译 CredentialTyper（Windows 登录界面自动填密码）"
# 用 Windows 自带的 csc.exe 编译成 .NET Framework 小程序：
#   - 不需要装任何运行库（Windows 必带 .NET Framework 4.x）；
#   - UIAutomationClient 在 WPF 目录里，Windows 必带。
$credSrc = "$root\tools\CredentialTyper.cs"
$credOut = "$installDir\CredentialTyper.exe"
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF"
if ((Test-Path $csc) -and (Test-Path "$wpf\UIAutomationClient.dll")) {
    & $csc /nologo /target:exe /out:"$credOut" `
        /r:"$wpf\UIAutomationClient.dll" /r:"$wpf\UIAutomationTypes.dll" /r:"$wpf\WindowsBase.dll" `
        "$credSrc"
    if ($LASTEXITCODE -eq 0 -and (Test-Path $credOut)) {
        Write-Host "[OK] CredentialTyper.exe 已编译" -ForegroundColor DarkGray
    } else {
        Warn "CredentialTyper 编译失败（登录界面自动填密码不可用）"
    }
} else {
    Warn "找不到 csc.exe 或 UIAutomationClient，CredentialTyper 未编译（登录界面自动填密码不可用）"
}

Step "复制 adb (platform-tools)"
$adbSrc = "$root\tools\platform-tools"
if (Test-Path "$adbSrc\adb.exe") {
    # adb.exe 正在运行时会锁住文件，先停掉 adb 服务端再复制
    # （同样要加超时 —— USB 链路不稳时 kill-server 会挂住）
    $adbExe = "$installDir\tools\platform-tools\adb.exe"
    if (Test-Path $adbExe) {
        $job = Start-Job -ScriptBlock {
            param($adb) & $adb kill-server 2>&1 | Out-Null
        } -ArgumentList $adbExe
        if (-not (Wait-Job $job -Timeout 8)) { Stop-Job $job -ErrorAction SilentlyContinue }
        Remove-Job $job -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 500
    }
    Get-Process -Name 'adb' -ErrorAction SilentlyContinue |
        ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 500

    New-Item -ItemType Directory -Force -Path "$installDir\tools\platform-tools" | Out-Null
    Copy-Item -Recurse -Force "$adbSrc\*" "$installDir\tools\platform-tools\"
    if (Test-Path "$installDir\tools\platform-tools\adb.exe") {
        Ok "adb 已复制"
    } else {
        throw "adb 复制失败：$installDir\tools\platform-tools\adb.exe 不存在"
    }
} else {
    Warn "未找到 $adbSrc\adb.exe，投屏将无法建立 USB 隧道"
}

Step "准备配置目录 $configDir"
New-Item -ItemType Directory -Force -Path $configDir | Out-Null
New-Item -ItemType Directory -Force -Path "$configDir\logs" | Out-Null
if (-not (Test-Path "$configDir\screenlink.json")) {
    @{
        Enabled          = $true
        # 采集源：session0（服务自己的 Session 0 画面）/ screen（整个屏幕）
        Source           = 'screen'
        # Agent 跑在哪个会话：
        #   console = 物理控制台会话（TigerVNC 服务模式：投控制台画面，不投远程桌面）
        #   auto    = 当前活动的交互式会话（远程时就是 RDP 会话）
        AgentSession     = 'console'
        # 锁定：绝不许切到 RDP 远程桌面
        #   * 平板端的切换会话请求被忽略
        #   * 控制台没画面时也不自动回退到交互式会话
        LockSession      = $true
        # 采集时附着哪个桌面：input（屏幕当前内容）/ default（会话默认桌面）
        CaptureDesktop   = 'input'
        WindowTitle     = ''
        Session0WindowTitle = ''
        ShowDemoWindow  = $false
        Region          = @{ X = 0; Y = 0; Width = 1280; Height = 720 }
        Fps              = 30
        # 码率：只是设定值（软件编码器是变码率，实际以日志里的「实测码率」为准）。
        # 走 USB 带宽够用，24 Mbps 画质明显好于 8 Mbps。
        Bitrate          = 24000000
        MaxWidth         = 2048
        MaxHeight        = 2048
        TouchReturn      = $true
        AutoLaunchAgent  = $true
        AgentPath        = ''
        LogDirectory     = ''
        AndroidPackage   = 'com.screenlink.android'
        AndroidActivity  = 'com.screenlink.android.MainActivity'
    } | ConvertTo-Json | Set-Content -Path "$configDir\screenlink.json" -Encoding UTF8
    Ok "已写入默认配置"
} else {
    Ok "配置已存在，保留原文件"
}

Step "注册服务"
# binPath 走 ScreenLink.Service.exe（Windows 服务宿主）
$binPath = "`"$installDir\ScreenLink.Service.exe`""
sc.exe create $serviceName binPath= $binPath start= auto DisplayName= "ScreenLink 副屏投屏服务" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "创建服务失败" }

sc.exe description $serviceName "把 Windows 画面投送到安卓平板；平板触摸可回传操作 Windows。需要用户登录（采集在交互式会话中由 Agent 完成）。" | Out-Null
sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
sc.exe config $serviceName start= auto | Out-Null
Ok "服务已注册（自动启动，崩溃自动重启）"

Step "启动服务"
Start-Service -Name $serviceName
Start-Sleep -Seconds 3
$svc = Get-Service -Name $serviceName
Ok "服务状态: $($svc.Status)"

Write-Host ""
Write-Host "==========================================" -ForegroundColor Green
Write-Host " 安装完成" -ForegroundColor Green
Write-Host "==========================================" -ForegroundColor Green
Write-Host "服务名    : $serviceName"
Write-Host "程序目录  : $installDir"
Write-Host "配置文件  : $configDir\screenlink.json"
Write-Host "日志目录  : $configDir\logs"
Write-Host ""
Write-Host "常用命令："
Write-Host "  查看状态  : Get-Service $serviceName"
Write-Host "  停止服务  : Stop-Service $serviceName"
Write-Host "  启动服务  : Start-Service $serviceName"
Write-Host "  卸载服务  : powershell -ExecutionPolicy Bypass -File `"$root\tools\uninstall-service.ps1`""
Write-Host ""
Write-Host "提示：采集需要用户已登录桌面。平板端应用需先启动（Windows 端会自动尝试拉起）。"
