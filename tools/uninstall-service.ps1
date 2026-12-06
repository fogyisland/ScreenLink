# 卸载 ScreenLink Windows 服务（需要管理员权限）。
#
# 用法：powershell -ExecutionPolicy Bypass -File tools\uninstall-service.ps1 [-RemoveFiles]

param([switch]$RemoveFiles)

$ErrorActionPreference = 'Stop'

$installDir = "$env:ProgramFiles\ScreenLink"
$configDir = "$env:ProgramData\ScreenLink"
$serviceName = 'ScreenLink'

function Step($msg) { Write-Host "[*] $msg" -ForegroundColor Cyan }
function Ok($msg) { Write-Host "[OK] $msg" -ForegroundColor Green }

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { Write-Error "需要管理员权限。" }

Step "停止并删除服务"
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $serviceName | Out-Null
    Ok "服务已删除"
} else {
    Ok "服务不存在，跳过"
}

Start-Sleep -Seconds 1

if ($RemoveFiles) {
    Step "删除程序目录 $installDir"
    if (Test-Path $installDir) { Remove-Item -Recurse -Force $installDir -ErrorAction SilentlyContinue }

    Step "删除配置目录 $configDir"
    if (Test-Path $configDir) { Remove-Item -Recurse -Force $configDir -ErrorAction SilentlyContinue }
    Ok "文件已清理"
} else {
    Write-Host "[*] 保留文件：$installDir 与 $configDir（加 -RemoveFiles 可一并删除）" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "卸载完成。" -ForegroundColor Green
