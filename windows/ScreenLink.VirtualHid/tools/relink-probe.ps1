<#
    relink-probe.ps1 —— 用现有的 .obj 重新链接一次，加 LLD map 文件，
    用来定位 .retplne / _guard_c / _guard_d / memset_ 这些节是谁带进来的。
#>
[CmdletBinding()]
param(
    [string] $Zig = "C:\Tools\zig\zig.exe",
    [string] $CacheDir = "$env:TEMP\screenlink-wdk",
    [string] $KmdfVersion = "1.35",
    [switch] $Minimal
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root = "D:\Screen\windows\ScreenLink.VirtualHid"
$here = if ($Minimal) { Join-Path $root "minimal" } else { $root }
$outDir = Join-Path $here "out"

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

$libs = @(
    (Join-Path $wdkLib "10.0.28000.0\km\x64\ntoskrnl.lib"),
    (Join-Path $wdkLib "10.0.28000.0\km\x64\BufferOverflowK.lib"),
    (Join-Path $wdkLib "wdf\kmdf\x64\$KmdfVersion\wdfdriverentry.lib"),
    (Join-Path $wdkLib "wdf\kmdf\x64\$KmdfVersion\wdfldr.lib")
)

if ($Minimal) {
    $objs = @((Join-Path $outDir "ScreenLinkMinimal.obj"), (Join-Path $outDir "stubs.obj"))
    $sys = Join-Path $outDir "probe-minimal.sys"
    $map = Join-Path $outDir "probe-minimal.map"
} else {
    $objs = @((Join-Path $outDir "ScreenLinkVirtualHid.obj"), (Join-Path $outDir "stubs.obj"))
    $sys = Join-Path $outDir "probe-full.sys"
    $map = Join-Path $outDir "probe-full.map"
}

& $Zig cc @commonFlags -nostdlib `
    "-Wl,--entry,DriverEntry" "-Wl,--subsystem,native" `
    "-Wl,-Map,$map" `
    @objs @libs -o $sys
if ($LASTEXITCODE -ne 0) { throw "链接失败" }
Write-Host "OK -> $sys"
Write-Host "MAP -> $map"
