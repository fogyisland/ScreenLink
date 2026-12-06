<#
    build-probe.ps1 —— 编译 / 签名 / 安装 / 启动一个探针驱动。

    用法：
        powershell -ExecutionPolicy Bypass -File probe\build-probe.ps1 -Name probe0 -Libs none
        powershell -ExecutionPolicy Bypass -File probe\build-probe.ps1 -Name probe1 -Libs ntoskrnl
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string] $Name,
    [ValidateSet("none","ntoskrnl","kmdf")][string] $Libs = "none",
    [string] $Zig = "C:\Tools\zig\zig.exe",
    [string] $CacheDir = "$env:TEMP\screenlink-wdk",
    [string] $KmdfVersion = "1.35",
    [switch] $NoSign,
    [switch] $NoInstall
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$outDir = Join-Path $here "out"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$wdkRoot = Join-Path $CacheDir "microsoft.windows.wdk.x64.10.0.28000.3231"
$sdkRoot = Join-Path $CacheDir "microsoft.windows.sdk.cpp.10.0.29648.1000-preview"
$wdkInc = Join-Path $wdkRoot "c\Include"
$wdkLib = Join-Path $wdkRoot "c\Lib"
$sdkInc = Join-Path $sdkRoot "c\Include\10.0.29648.0"

$commonFlags = @(
    "-target", "x86_64-windows-gnu",
    "-ffreestanding", "-fno-builtin", "-fno-stack-protector", "-mno-red-zone",
    "-fms-extensions", "-fno-exceptions", "-fno-rtti",
    "-D_MSC_VER=1930", "-D_MSC_FULL_VER=193000000",
    "-DNTDDI_VERSION=0x0A000000",
    "-D_KERNEL_MODE", "-D_WIN64", "-D_AMD64_", "-D__amd64__",
    "-include", (Join-Path $root "compat\prelude.h"),
    "-I", (Join-Path $root "compat"),
    "-I", (Join-Path $sdkInc "um"),
    "-I", (Join-Path $sdkInc "shared"),
    "-I", (Join-Path $wdkInc "10.0.28000.0\km"),
    "-I", (Join-Path $wdkInc "wdf\kmdf\$KmdfVersion"),
    "-I", $here,
    "-Wall", "-Wno-unused-parameter", "-Wno-unused-function", "-Wno-microsoft-cast",
    "-Wno-unknown-pragmas", "-Wno-ignored-pragma-intrinsic", "-Wno-pointer-to-int-cast",
    "-Wno-int-to-pointer-cast", "-Wno-pedantic"
)

$src = Join-Path $here "$Name.c"
$obj = Join-Path $outDir "$Name.obj"
Write-Host "== 编译 $src =="
& $Zig cc @commonFlags -c $src -o $obj
if ($LASTEXITCODE -ne 0) { throw "编译失败" }

$libList = @()
switch ($Libs) {
    "none"     { }
    "ntoskrnl" { $libList = @((Join-Path $wdkLib "10.0.28000.0\km\x64\ntoskrnl.lib")) }
    "kmdf"     { $libList = @(
                    (Join-Path $wdkLib "10.0.28000.0\km\x64\ntoskrnl.lib"),
                    (Join-Path $wdkLib "10.0.28000.0\km\x64\BufferOverflowK.lib"),
                    (Join-Path $wdkLib "wdf\kmdf\x64\$KmdfVersion\wdfdriverentry.lib"),
                    (Join-Path $wdkLib "wdf\kmdf\x64\$KmdfVersion\wdfldr.lib")) }
}

$sys = Join-Path $outDir "$Name.sys"
Write-Host "== 链接 (libs=$Libs) =="
& $Zig cc @commonFlags -nostdlib `
    "-Wl,--entry,DriverEntry" "-Wl,--subsystem,native" `
    $obj @libList -o $sys
if ($LASTEXITCODE -ne 0) { throw "链接失败" }
Write-Host ("  {0}  {1:N0} 字节" -f $sys, (Get-Item $sys).Length)

if ($NoSign) { Write-Host "跳过签名/安装"; exit 0 }

$pfx = Join-Path $root "out\ScreenLinkVirtualHid.pfx"
$signtool = Get-ChildItem $CacheDir -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like "*x64*" } | Select-Object -First 1 -ExpandProperty FullName
Write-Host "== 签名 =="
& $signtool sign /fd sha256 /f $pfx /p screenlink /a $sys 2>&1 |
    Select-String "Successfully signed|Error" | ForEach-Object { "  " + $_.Line.Trim() }

if ($NoInstall) { exit 0 }

# ---- INF ----
$svcName = $Name
$infText = @"
; probe $Name
[Version]
Signature="`$WINDOWS NT`$"
Class=System
ClassGuid={4D36E97D-E325-11CE-BFC1-08002BE10318}
Provider=%ManufacturerString%
DriverVer=01/01/2026,1.0.0.0
CatalogFile=$Name.cat
PnpLockdown=1

[ControlFlags]
ExcludeFromSelect=*

[DestinationDirs]
DefaultDestDir=13

[SourceDisksNames]
1=%DiskDesc%,,,

[SourceDisksFiles]
$Name.sys=1

[Manufacturer]
%ManufacturerString%=Standard,NTx86,ntamd64,ntarm64.10.0...22000

[Standard.NTx86]
%DeviceDesc%=Device,Root\$svcName

[Standard.NtAMD64]
%DeviceDesc%=Device,Root\$svcName

[Standard.ntarm64.10.0...22000]
%DeviceDesc%=Device,Root\$svcName

[Device.NT]
CopyFiles=KMDriverCopy

[Device.NT.Services]
AddService=$svcName,0x00000002,Service_Inst

[Service_Inst]
DisplayName=%SvcDesc%
ServiceType=1
StartType=3
ErrorControl=1
ServiceBinary=%13%\$Name.sys

[KMDriverCopy]
$Name.sys

[Strings]
ManufacturerString="ScreenLink"
DeviceDesc="ScreenLink Probe $Name"
SvcDesc="ScreenLink Probe $Name"
DiskDesc="ScreenLink Probe $Name Install Disk"
"@
if ($Libs -eq "kmdf") {
    $infText = $infText -replace '(\[Device\.NT\.Services\])', "[Device.NT.Wdf]`r`nKmdfService=$svcName,WdfSect`r`n`r`n[WdfSect]`r`nKmdfLibraryVersion=$KmdfVersion`r`n`r`n`$1"
}
$inf = Join-Path $outDir "$Name.inf"
[System.IO.File]::WriteAllText($inf, $infText, (New-Object System.Text.UTF8Encoding($false)))

$staging = Join-Path $env:TEMP "screenlink-probe-$Name"
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path $staging | Out-Null
Copy-Item $sys $staging -Force
Copy-Item $inf $staging -Force

$inf2cat = Get-ChildItem $CacheDir -Recurse -Filter "Inf2Cat.exe" -ErrorAction SilentlyContinue |
           Select-Object -First 1 -ExpandProperty FullName
if ($inf2cat) {
    & $inf2cat /driver:$staging /os:10_X64,10_19H1_X64,10_CO_X64,10_NI_X64 2>&1 |
        Select-String "Errors|Warnings|Catalog|error" | ForEach-Object { "    " + $_.Line.Trim() }
    $cat = Get-ChildItem $staging -Filter "*.cat" | Select-Object -First 1
    if ($cat) {
        & $signtool sign /fd sha256 /f $pfx /p screenlink /a $cat.FullName 2>&1 |
            Select-String "Successfully signed|Error" | ForEach-Object { "    " + $_.Line.Trim() }
    }
}

Write-Host "== 安装 =="
& pnputil /add-driver (Join-Path $staging "$Name.inf") /install 2>&1 | ForEach-Object { "  " + $_ }

$devcon = Get-ChildItem $CacheDir -Recurse -Filter "devcon.exe" -ErrorAction SilentlyContinue |
          Where-Object { $_.FullName -like "*x64*" } | Select-Object -First 1 -ExpandProperty FullName
if ($devcon) {
    Push-Location $staging
    try { & $devcon install "$Name.inf" "root\$svcName" 2>&1 | ForEach-Object { "  " + $_ } }
    finally { Pop-Location }
}

Start-Sleep -Seconds 2
Write-Host ""
Write-Host "== sc start $svcName =="
& sc.exe start $svcName 2>&1 | ForEach-Object { "  " + $_ }
Write-Host ""
Write-Host "== sc query $svcName =="
& sc.exe query $svcName 2>&1 | ForEach-Object { "  " + $_ }
Write-Host ""
Write-Host "== 最近的错误 =="
Get-WinEvent -FilterHashtable @{LogName='System'; StartTime=(Get-Date).AddMinutes(-2)} -ErrorAction SilentlyContinue |
    Where-Object { $_.Message -like "*$svcName*" } | Select-Object -First 4 | ForEach-Object {
        $m = ($_.Message -replace "`r`n"," | ") -replace "`n"," "
        if ($m.Length -gt 200) { $m = $m.Substring(0,200) }
        "  [" + $_.Id + "] " + $m
    }
