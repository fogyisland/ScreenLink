# install-umdf.ps1 —— 安装 / 卸载 / 查询虚拟 HID 驱动
#
# ⚠️ 这个脚本现在只是**转发**。真正的实现在产品代码里：
#      windows\ScreenLink.Windows.Core\Input\VirtualHidDriverInstaller.cs
#
# 为什么转发而不是自己干
# ----------------------
# 以前这个脚本用 devcon + inf2cat + pnputil 拼了一套安装流程，但：
#   * inf2cat 在这台机器上是坏的（任何参数都报 "Parameter format not correct"）
#   * devcon 不是系统自带工具，绿色版（UP\Windows）里根本没有
#   * 界面上点「安装驱动」时走的又是另一条路径 → 两套逻辑必然漂移
#     （实测就漂移过：脚本装得好好的，界面装完是黄叹号）
#
# 现在界面 / 安装器 / 这个脚本**都调同一份代码**（MfTest.exe hiddrv 或
# ScreenLink.exe --install-hid-worker），所以行为不可能不一致。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File install-umdf.ps1 status    查状态
#   powershell -ExecutionPolicy Bypass -File install-umdf.ps1 install   安装
#   powershell -ExecutionPolicy Bypass -File install-umdf.ps1 remove    卸载
#   powershell -ExecutionPolicy Bypass -File install-umdf.ps1 cycle     卸→装→按键自检
#
# 需要先跑过 build-umdf.ps1（它会产出 out\ScreenLinkHidUmdf.dll + .cat + inf）。

param(
    [ValidateSet("status", "install", "remove", "cycle")]
    [string] $Action = "status"
)

$ErrorActionPreference = "Continue"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Repo = Split-Path -Parent (Split-Path -Parent $Root)

# MfTest 是诊断工具集，它带着 hiddrv 子命令（走产品代码路径）
$MfTest = Join-Path $Repo "windows\MfTest\bin\Release\net8.0-windows\win-x64\MfTest.exe"
if (-not (Test-Path $MfTest)) {
    Write-Host "找不到 MfTest.exe：$MfTest"
    Write-Host "先编译诊断工具："
    Write-Host "  cd $Repo\windows"
    Write-Host "  dotnet build MfTest\MfTest.csproj -c Release"
    exit 1
}

# MfTest 从 <exe>\vhf\ 里找驱动包 → 把刚构建的产物放过去
$MfDir = Split-Path -Parent $MfTest
$MfVhf = Join-Path $MfDir "vhf"
$Out   = Join-Path $Root "out"

if (Test-Path $Out) {
    New-Item -ItemType Directory -Force -Path $MfVhf | Out-Null
    Copy-Item (Join-Path $Out "*") $MfVhf -Force -ErrorAction SilentlyContinue
}

Write-Host "== 虚拟 HID 驱动：$Action =="
Write-Host ""

# 注意：install / remove / cycle 都要管理员。没提权时
# VirtualHidDriverInstaller 会弹 UAC 拉起自己的 --install-hid-worker 子进程，
# 所以这个脚本本身**不需要**在管理员 shell 里跑。
& $MfTest hiddrv $Action
exit $LASTEXITCODE
