<#
.SYNOPSIS
    让**物理控制台会话**开机自动登录 —— 这是"插上 USB 就能看到工位机器桌面"的前提。

.DESCRIPTION
    为什么需要它：

    投屏（console 模式）要投的是物理控制台会话。
    * 控制台会话**有已登录用户** → 它就在渲染桌面，我们采集得到，平板还能点；
    * 控制台会话**没人登录**（或锁屏）→ 会话切到 Winlogon 的**安全桌面**，
      画面虽然能抓到（登录界面），但**键盘注入会被 Windows 拒绝**：

          SendInput → err=5 (ACCESS_DENIED)

      这是 Windows 的安全设计：安全桌面只接受物理键盘和 SAS（Ctrl+Alt+Del），
      连 SYSTEM 进程注入进去也会被拒。PostMessage 也不行 ——
      凭据界面是 DirectUI 窗口，不处理窗口消息。

    所以"平板上直接输密码登录工位机器"这条路需要 UI Automation
    （KVM 类产品的做法），不是靠 SendInput。

    而**自动登录**能绕开整个问题：
    控制台会话一开机就有用户 → 永远不进安全桌面 → 采集和注入都正常。

.PARAMETER UserName
    控制台自动登录用的账号（默认 Administrator）。

.PARAMETER Password
    密码。省略则交互式询问（不回显）。

.PARAMETER Domain
    域（单机留空）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\enable-console-autologon.ps1
    powershell -ExecutionPolicy Bypass -File tools\enable-console-autologon.ps1 -UserName Administrator
#>
[CmdletBinding()]
param(
    [string]$UserName = "Administrator",
    [string]$Password = "",
    [string]$Domain = ""
)

$ErrorActionPreference = "Stop"

$key = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"

if (-not $Password) {
    $sec = Read-Host -AsSecureString -Prompt "请输入 $UserName 的密码（不会回显）"
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)
    $Password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
}

if (-not $Password) { throw "密码为空，已取消" }

Write-Host "=== 设置控制台自动登录 ===" -ForegroundColor Cyan
Write-Host "账号: $UserName" -ForegroundColor DarkGray

New-ItemProperty -Path $key -Name "AutoAdminLogon" -Value "1" -PropertyType String -Force | Out-Null
New-ItemProperty -Path $key -Name "DefaultUserName" -Value $UserName -PropertyType String -Force | Out-Null
New-ItemProperty -Path $key -Name "DefaultPassword" -Value $Password -PropertyType String -Force | Out-Null
if ($Domain) {
    New-ItemProperty -Path $key -Name "DefaultDomainName" -Value $Domain -PropertyType String -Force | Out-Null
}

Write-Host "已写入 $key" -ForegroundColor Green
Write-Host ""
Write-Host "重启后生效。生效后：" -ForegroundColor Cyan
Write-Host "  1. 物理控制台会话会自动登录 → 桌面正常渲染 → 平板能投到画面" -ForegroundColor DarkGray
Write-Host "  2. 触摸/键盘注入不走安全桌面 → 平板上的点击直接生效" -ForegroundColor DarkGray
Write-Host ""
Write-Host "注意：开机后不用再插拔显示器，Windows 会直接进桌面。" -ForegroundColor DarkGray
Write-Host "（自动登录会把明文密码存在注册表里，仅建议在受控的工位机器上使用）" -ForegroundColor Yellow

# 顺便把服务配成 console 模式
$cfgPath = "$env:ProgramData\ScreenLink\screenlink.json"
if (Test-Path $cfgPath) {
    try {
        $cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
        $cfg.AgentSession = "console"
        $cfg | Add-Member -NotePropertyName "LockSession" -NotePropertyValue $true -Force
        $cfg | ConvertTo-Json -Depth 5 | Set-Content $cfgPath -Encoding UTF8
        Write-Host "已把 screenlink.json 设为 AgentSession=console + LockSession=true" -ForegroundColor Green
    } catch {
        Write-Host "更新配置失败: $($_.Exception.Message)" -ForegroundColor Yellow
    }
}

Write-Host ""
Write-Host "重启命令: Restart-Computer" -ForegroundColor DarkGray
