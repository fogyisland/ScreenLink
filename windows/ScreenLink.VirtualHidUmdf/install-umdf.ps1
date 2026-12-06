# install-umdf.ps1 —— 签名 + 打包 + 安装 UMDF2+VHF 虚拟 HID 驱动
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File install-umdf.ps1
#   powershell -ExecutionPolicy Bypass -File install-umdf.ps1 -Uninstall
#
# ⚠️ 签名用的是仓库里的**测试证书**（自签名 + test mode）。
#    正式分发必须换成 attestation 签名（微软合作伙伴中心）——
#    见 docs/GENERALIZATION-PLAN.md「驱动分发」一节。
param(
    [switch] $Uninstall,
    [string] $CertPfx = "..\ScreenLink.VirtualHid\out\ScreenLinkVirtualHid.pfx",
    [string] $CertPwd = "screenlink"
)

$ErrorActionPreference = "Continue"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$Root     = Split-Path -Parent $MyInvocation.MyCommand.Path
$Out      = Join-Path $Root "out"
$KitsRoot = "C:\Program Files (x86)\Windows Kits\10"
$Inf      = Join-Path $Out "ScreenLinkVhfUmdf.inf"
$Dll      = Join-Path $Out "ScreenLinkVhfUmdf.dll"
$Cat      = Join-Path $Out "ScreenLinkVhfUmdf.cat"
$Devcon   = Get-ChildItem "$KitsRoot\Tools" -Recurse -Filter "devcon.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match "x64" } | Select-Object -First 1
$Inf2Cat  = Get-ChildItem "$KitsRoot\bin" -Recurse -Filter "inf2cat.exe" -ErrorAction SilentlyContinue |
            Select-Object -First 1
$Signtool = Get-ChildItem "$KitsRoot\bin" -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match "x64" } | Select-Object -First 1

function Say($m) { Write-Host $m }

# ---------- 卸载 ----------
if ($Uninstall) {
    Say "== 卸载 =="
    if ($Devcon) {
        & $Devcon.FullName remove "ScreenLinkVhf" 2>&1 | ForEach-Object { "  $_" }
        & $Devcon.FullName remove "@Root\ScreenLinkVhf" 2>&1 | ForEach-Object { "  $_" }
    }
    pnputil /delete-driver ScreenLinkVhfUmdf.inf /uninstall /force 2>&1 |
        Select-Object -First 4 | ForEach-Object { "  $($_.ToString().Trim())" }
    Say "完成"
    return
}

# ---------- 1) 编译 ----------
Say "== 1) 编译 =="
& (Join-Path $Root "build-umdf.ps1") -NoSign 2>&1 | Select-String "产物|error|LNK" |
    ForEach-Object { "  $($_.Line.Trim())" }
if (-not (Test-Path $Dll)) { Say "没有 $Dll，先编译"; exit 1 }

# ---------- 2) 签名 ----------
Say "== 2) 签名 =="
$pfxPath = if ([System.IO.Path]::IsPathRooted($CertPfx)) { $CertPfx } else { Join-Path $Root $CertPfx }
if (-not (Test-Path $pfxPath)) { Say "找不到证书 $pfxPath"; exit 1 }
& $Signtool.FullName sign /fd sha256 /f $pfxPath /p $CertPwd /a $Dll 2>&1 |
    Select-Object -Last 3 | ForEach-Object { "  $($_.ToString().Trim())" }
if ($LASTEXITCODE -ne 0) { Say "签名失败"; exit 1 }

# ---------- 3) inf2cat ----------
Say "== 3) 生成 .cat =="
Copy-Item $Inf (Join-Path $Out "ScreenLinkVhfUmdf.inf") -Force -ErrorAction SilentlyContinue
Push-Location $Out
& $Inf2Cat.FullName /driver:. /os:10_19H1_X64,10_VB_X64,10_CO_X64,10_NI_X64,10_GE_X64 "ScreenLinkVhfUmdf.inf" 2>&1 |
    Select-Object -Last 6 | ForEach-Object { "  $($_.ToString().Trim())" }
Pop-Location
if (-not (Test-Path $Cat)) { Say "没有生成 $Cat"; exit 1 }
Say ("  {0}  {1} 字节" -f (Split-Path $Cat -Leaf), (Get-Item $Cat).Length)

# ---------- 4) 安装（root 枚举设备） ----------
Say "== 4) 安装 =="
Say "  devcon: $($Devcon.FullName)"
& $Devcon.FullName install "ScreenLinkVhfUmdf.inf" "Root\ScreenLinkVhf" 2>&1 |
    Select-Object -Last 8 | ForEach-Object { "  $($_.ToString().Trim())" }

Say "== 5) 结果 =="
Get-PnpDevice -ErrorAction SilentlyContinue |
    Where-Object { $_.InstanceId -like "*ScreenLinkVhf*" -or $_.FriendlyName -match "ScreenLink" } |
    ForEach-Object { "  设备: $($_.FriendlyName)  状态=$($_.Status)  问题=$($_.Problem)  Id=$($_.InstanceId)" }

Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-DriverFrameworks-UserMode/Operational'; StartTime=(Get-Date).AddMinutes(-3)} -ErrorAction SilentlyContinue |
    Select-Object -First 6 | ForEach-Object { "  事件[$($_.Id)]: " + (($_.Message -split "`n" | Select-Object -First 1)) }

Say "完成"
