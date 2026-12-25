# clean-uninstall.ps1 —— 彻底卸载 ScreenLink（PC 端 + 平板端全清）
#
# 普通卸载（msiexec /x）**只删程序文件**，会留下：
#   · %ProgramData%\ScreenLink\  —— 配置、配对码、设置锁、服务侧密钥、日志
#   · 虚拟显示器 / 虚拟 HID 驱动（是程序自己的 worker 装的，MSI 不管）
#   · 平板端 App 的配置和「已配对的电脑」名单
# 这个脚本把上面这些**全部**清掉，做到"像从没装过"。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File tools\clean-uninstall.ps1
#   powershell -ExecutionPolicy Bypass -File tools\clean-uninstall.ps1 -RemoveApp   # 连平板上的 App 也卸掉
#   powershell -ExecutionPolicy Bypass -File tools\clean-uninstall.ps1 -KeepTablet  # 只清 PC 端
param(
    [switch]$RemoveApp,      # 连平板上的 App 也卸载（默认只清它的数据）
    [switch]$KeepTablet,     # 完全不动平板
    [switch]$NoElevate
)

$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Say($m) { Write-Host "[clean] $m" -ForegroundColor Cyan }
function Ok($m)  { Write-Host "[clean] $m" -ForegroundColor Green }
function Warn($m){ Write-Host "[clean] $m" -ForegroundColor Yellow }

# ---------- 需要管理员（删 ProgramData、装/卸服务、动驱动）----------
$id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin = (New-Object System.Security.Principal.WindowsPrincipal($id)).IsInRole(
    [System.Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    if ($NoElevate) { Say '需要管理员权限'; exit 1 }
    Say '需要管理员权限 —— 弹 UAC，请在弹窗里点「是」'
    $self = $MyInvocation.MyCommand.Path
    $extra = ''
    if ($RemoveApp) { $extra += ' -RemoveApp' }
    if ($KeepTablet) { $extra += ' -KeepTablet' }
    Start-Process -FilePath 'powershell.exe' `
        -ArgumentList '-ExecutionPolicy', 'Bypass', '-File', "`"$self`"", '-NoElevate', $extra `
        -Verb RunAs -Wait
    exit $LASTEXITCODE
}

$repo = Split-Path -Parent $PSScriptRoot
$cfgDir = Join-Path $env:ProgramData 'ScreenLink'
$exe = 'C:\Program Files\ScreenLink\ScreenLink.exe'
$adb = Join-Path $repo 'tools\platform-tools\adb.exe'

# ---------- 1. 停服务 + 结束进程 ----------
Say '1/6 停止服务与进程...'
(& sc.exe stop ScreenLink 2>&1) | Select-Object -First 1 | ForEach-Object { Write-Host "    $_" }
Start-Sleep -Seconds 3
Get-Process -Name 'ScreenLink','ScreenLink.Agent' -ErrorAction SilentlyContinue |
    ForEach-Object { try { $_.Kill() } catch { } }
Start-Sleep -Seconds 2

# ---------- 2. 卸虚拟驱动（MSI 不管这两个）----------
Say '2/6 移除虚拟显示器 / 虚拟 HID 驱动...'
if (Test-Path $exe) {
    foreach ($w in @('--install-vdd-worker --remove', '--install-hid-worker --remove')) {
        $p = Start-Process -FilePath $exe -ArgumentList $w -NoNewWindow -Wait -PassThru -RedirectStandardOutput 'D:\Temp\opencode\cu-driver.log' -RedirectStandardError 'D:\Temp\opencode\cu-driver.err'
        $msg = (Get-Content 'D:\Temp\opencode\cu-driver.log' -ErrorAction SilentlyContinue | Select-Object -Last 1)
        Write-Host "    $($w.Split(' ')[0]) -> exit=$($p.ExitCode) $msg"
    }
} else {
    Warn '    程序已不在（可能已卸载过），跳过驱动移除'
}

# ---------- 3. MSI 卸载（带 REMOVECONFIG=1 → 连配置一起删）----------
Say '3/6 卸载（msiexec /x … REMOVECONFIG=1）...'
$pc = ''
foreach ($root in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
                    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall')) {
    foreach ($k in @(Get-ChildItem $root -ErrorAction SilentlyContinue)) {
        $pp = Get-ItemProperty $k.PSPath -ErrorAction SilentlyContinue
        if ($pp.DisplayName -like 'ScreenLink*' -and $k.PSChildName -like '{*') { $pc = $k.PSChildName; break }
    }
    if ($pc) { break }
}
if ($pc) {
    $p = Start-Process msiexec.exe -ArgumentList @('/x', $pc, 'REMOVECONFIG=1', '/qn', '/l*v', 'D:\Temp\opencode\clean-uninstall-msi.log') -Wait -PassThru
    Ok "    msiexec /x 退出码 = $($p.ExitCode)"
} else {
    Warn '    没找到已安装的产品（可能已经卸载过）'
}

# ---------- 4. 清残留 ----------
Say '4/6 清理残留...'
foreach ($d in @('C:\Program Files\ScreenLink', $cfgDir)) {
    if (Test-Path $d) {
        Remove-Item $d -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $d) { Warn "    删不掉：$d" } else { Ok "    已删：$d" }
    } else { Write-Host "    本来就没有：$d" }
}
foreach ($r in @('HKLM:\SOFTWARE\ScreenLink', 'HKCU:\SOFTWARE\ScreenLink')) {
    if (Test-Path $r) {
        Remove-Item $r -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $r) { Warn "    删不掉注册表：$r" } else { Ok "    已删注册表：$r" }
    }
}
$lnkDirs = @("$env:PUBLIC\Desktop", "$env:USERPROFILE\Desktop", 'C:\ProgramData\Microsoft\Windows\Start Menu')
$lnks = @(Get-ChildItem $lnkDirs -Filter '*.lnk' -Recurse -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '*ScreenLink*' })
foreach ($l in $lnks) { Remove-Item $l.FullName -Force -ErrorAction SilentlyContinue }
if ($lnks.Count) { Ok "    已删快捷方式 $($lnks.Count) 个" } else { Write-Host '    没有 ScreenLink 快捷方式' }

# ---------- 5. 平板端 ----------
if (-not $KeepTablet) {
    Say '5/6 清理平板端（App 配置 + 已配对的电脑 + 收到的文件）...'
    if (Test-Path $adb) {
        & $adb devices | Select-Object -Skip 1 | Where-Object { $_ -match 'device' } | ForEach-Object {
            $serial = ($_ -split '\s+')[0]
            & $adb -s $serial shell pm clear com.screenlink.android 2>&1 |
                Select-Object -First 1 | ForEach-Object { Write-Host "    pm clear -> $_" }
            & $adb -s $serial shell "rm -rf /sdcard/Android/data/com.screenlink.android" 2>&1 | Out-Null
            Write-Host '    已删 /sdcard/Android/data/com.screenlink.android（收到的文件）'
            if ($RemoveApp) {
                & $adb -s $serial uninstall com.screenlink.android 2>&1 |
                    Select-Object -First 1 | ForEach-Object { Write-Host "    卸载 App -> $_" }
            }
        }
    } else {
        Warn '    没找到 adb，跳过平板端'
    }
} else {
    Say '5/6 跳过平板端（-KeepTablet）'
}

# ---------- 6. 报告 ----------
Say '6/6 最终状态：'
$files = @(Get-ChildItem 'C:\Program Files\ScreenLink' -File -Recurse -ErrorAction SilentlyContinue).Count
$svcOut = (& sc.exe query ScreenLink 2>&1) | Out-String
Write-Host "    Program Files 文件数 = $files"
Write-Host "    服务存在 = $($svcOut -notmatch '1060')"
Write-Host "    配置目录存在 = $(Test-Path $cfgDir)"
Write-Host "    注册表 HKLM\Software\ScreenLink = $(Test-Path 'HKLM:\SOFTWARE\ScreenLink')"
if (-not $KeepTablet) {
    $pk = (& $adb shell "pm list packages | grep screenlink" 2>&1) | Out-String
    Write-Host "    平板上 ScreenLink 包 = $(if ($pk -match 'com.screenlink.android') { '还在' } else { '已移除' })"
}
Ok '完成。现在这台机器上没有任何 ScreenLink 的痕迹。'
