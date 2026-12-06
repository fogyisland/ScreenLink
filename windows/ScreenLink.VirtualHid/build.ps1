<#
    build.ps1 —— ⚠️ 已废弃（DEPRECATED），别再用了

    这个 zig/clang 版本产出的镜像会蓝屏，两个原因：

      1. `/entry:DriverEntry` —— 跳过 FxDriverEntryWorker，KMDF 函数表
         是 NULL，第一次调 WdfXxx 就 0x7E。
      2. lld-link 会产出**特性为 0 的节**（_guard_c / _guard_d /
         .retplne / memset_）和**重名的 .data 节**，内存管理器在
         MiProtectSystemImage 阶段（HVCI 下必走）直接 0x1A。

    请改用 build-msvc.ps1（MSVC + WDK 标准工具链）。

    保留本文件只作历史参考。
#>

[CmdletBinding()]
param(
    # Zig 的路径（zig.exe）。默认 C:\Tools\zig\zig.exe
    [string] $Zig = "C:\Tools\zig\zig.exe",

    # 缓存目录（下载的 nupkg + 解压出来的头文件/库）
    [string] $CacheDir = "$env:TEMP\screenlink-wdk",

    # 跳过签名
    [switch] $NoSign,

    # 只编译不链接（调试用）
    [switch] $CompileOnly
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

# ---- 硬性拦截：这条工具链产出的 .sys 会蓝屏，不许再跑 ----
throw ("build.ps1 已废弃：zig/lld-link 产出的镜像会蓝屏（0x7E 函数表 NULL / " +
       "0x1A 0 特性节）。请用 build-msvc.ps1。")

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$outDir = Join-Path $here "out"

# ---------------------------------------------------------------------
# NuGet 包
# ---------------------------------------------------------------------
$SdkPkg = "microsoft.windows.sdk.cpp"
$SdkVer = "10.0.29648.1000-preview"
$WdkPkg = "microsoft.windows.wdk.x64"
$WdkVer = "10.0.28000.3231"

function Get-NugetPackage {
    param([string]$Id, [string]$Version, [string]$Dir)

    $nupkg = Join-Path $Dir "$Id.$Version.nupkg"
    $extracted = Join-Path $Dir "$Id.$Version"

    if (Test-Path (Join-Path $extracted ".extracted")) {
        Write-Host "  已缓存: $Id $Version"
        return $extracted
    }

    if (-not (Test-Path $nupkg)) {
        $url = "https://api.nuget.org/v3-flatcontainer/$Id/$Version/$Id.$Version.nupkg"
        Write-Host "  下载 $Id $Version ..."
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest -Uri $url -OutFile $nupkg -UseBasicParsing -TimeoutSec 1800
        Write-Host ("    完成 {0:N1} MB / {1:N0}s" -f ((Get-Item $nupkg).Length / 1MB), $sw.Elapsed.TotalSeconds)
    }

    if (Test-Path $extracted) { Remove-Item $extracted -Recurse -Force }
    Write-Host "  解压 $Id ..."
    $zip = Join-Path $Dir "$Id.zip"
    Copy-Item $nupkg $zip -Force
    Expand-Archive -Path $zip -DestinationPath $extracted -Force
    Remove-Item $zip -Force
    New-Item -ItemType File -Path (Join-Path $extracted ".extracted") -Force | Out-Null

    return $extracted
}

# ---------------------------------------------------------------------
# 给 WDK 的头文件打补丁（clang 比 MSVC 严格的地方）
# ---------------------------------------------------------------------
function Patch-WdkHeaders {
    param([string]$IncludeDir)

    Write-Host "  打补丁 ..."

    # ---- 1. wdm.h：重复的 enum _POOL_TYPE ----
    # MSVC 容忍两份一模一样的枚举定义，clang 不容忍。
    $wdm = Join-Path $IncludeDir "10.0.28000.0\km\wdm.h"
    if (Test-Path $wdm) {
        $t = [System.IO.File]::ReadAllText($wdm, [System.Text.Encoding]::UTF8)
        if ($t -notmatch 'ScreenLink: POOL_TYPE') {
            $t = [regex]::Replace($t,
                '(?s)(typedef _Enum_is_bitflag_ enum _POOL_TYPE \{.*?\} _Enum_is_bitflag_ POOL_TYPE;)',
                "#if 0 // ScreenLink: POOL_TYPE (duplicate)`r`n`$1`r`n#endif")
            [System.IO.File]::WriteAllText($wdm, $t, (New-Object System.Text.UTF8Encoding($false)))
            Write-Host "    wdm.h: 重复的 POOL_TYPE 已屏蔽"
        }
    }

    # ---- 2. wdfdevice.h / wdfrequest.h：WDF_REQUEST_TYPE ----
    # wdfdevice.h 只前置声明了 enum _WDF_REQUEST_TYPE（在 C 模式下连前置声明都没有），
    # 但它在 wdfrequest.h（真正的定义）之前就把它用作参数类型了。
    # MSVC 允许"原型里的参数类型不完整"，clang 不允许。
    # 办法：把整个枚举搬到 wdfdevice.h 里，wdfrequest.h 那份删掉。
    $wdfDevice = Join-Path $IncludeDir "wdf\kmdf\1.33\wdfdevice.h"
    $wdfRequest = Join-Path $IncludeDir "wdf\kmdf\1.33\wdfrequest.h"

    if ((Test-Path $wdfDevice) -and (Test-Path $wdfRequest)) {

        $rq = [System.IO.File]::ReadAllText($wdfRequest, [System.Text.Encoding]::UTF8)
        $m = [regex]::Match($rq, '(?s)typedef enum _WDF_REQUEST_TYPE \{.*?\} WDF_REQUEST_TYPE;')
        if ($m.Success) {
            $enumBody = $m.Value
            $rq = $rq.Remove($m.Index, $m.Length)
            [System.IO.File]::WriteAllText($wdfRequest, $rq, (New-Object System.Text.UTF8Encoding($false)))

            $dv = [System.IO.File]::ReadAllText($wdfDevice, [System.Text.Encoding]::UTF8)
            $pattern = '(?m)^#ifdef __cplusplus\r?\nenum _WDF_REQUEST_TYPE : int;\r?\n#endif\r?\ntypedef enum _WDF_REQUEST_TYPE WDF_REQUEST_TYPE;'
            $replacement = "/* ScreenLink: 提前定义完整枚举（clang 不允许原型里用不完整枚举类型） */`r`n" + $enumBody
            $rx = [regex]::new($pattern)
            $newDv = $rx.Replace($dv, { param($m) $replacement }, 1)
            if ($newDv -eq $dv) {
                throw "wdfdevice.h 里找不到 _WDF_REQUEST_TYPE 的前置声明，补丁没打上"
            }
            [System.IO.File]::WriteAllText($wdfDevice, $newDv, (New-Object System.Text.UTF8Encoding($false)))
            Write-Host "    wdfdevice.h / wdfrequest.h: WDF_REQUEST_TYPE 已前置"
        }
    }
}

# ---------------------------------------------------------------------
# 准备依赖
# ---------------------------------------------------------------------
if (-not (Test-Path $Zig)) {
    throw "找不到 zig.exe：$Zig`n先装 Zig（https://ziglang.org/download/），或者用 -Zig 指定路径"
}

New-Item -ItemType Directory -Force -Path $CacheDir | Out-Null
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

Write-Host "== 准备 WDK / SDK =="
$sdkRoot = Get-NugetPackage -Id $SdkPkg -Version $SdkVer -Dir $CacheDir
$wdkRoot = Get-NugetPackage -Id $WdkPkg -Version $WdkVer -Dir $CacheDir

$sdkInc = Join-Path $sdkRoot "c\Include\10.0.29648.0"
$wdkInc = Join-Path $wdkRoot "c\Include"
$wdkLib = Join-Path $wdkRoot "c\Lib"

if (-not (Test-Path (Join-Path $sdkInc "shared\ntdef.h"))) {
    throw "SDK 包里没有 shared\ntdef.h，版本可能不对"
}

Patch-WdkHeaders -IncludeDir $wdkInc

# ---------------------------------------------------------------------
# 编译
# ---------------------------------------------------------------------
Write-Host "== 编译 =="

$commonFlags = @(
    "-target", "x86_64-windows-gnu",
    "-ffreestanding", "-fno-builtin", "-fno-stack-protector", "-mno-red-zone",
    "-fms-extensions", "-fno-exceptions", "-fno-rtti",
    "-D_MSC_VER=1930", "-D_MSC_FULL_VER=193000000",
    # vhf.h 靠 NTDDI_VERSION 决定要不要展开内容，
    # 而内核头文件链里不一定包含 sdkddkver.h，所以这里直接给死。
    "-DNTDDI_VERSION=0x0A000000",
    "-D_KERNEL_MODE", "-D_WIN64", "-D_AMD64_", "-D__amd64__",
    "-include", (Join-Path $here "compat\prelude.h"),
    "-I", (Join-Path $here "compat"),
    "-I", (Join-Path $sdkInc "um"),
    "-I", (Join-Path $sdkInc "shared"),
    "-I", (Join-Path $wdkInc "10.0.28000.0\km"),
    "-I", (Join-Path $wdkInc "wdf\kmdf\1.33"),
    "-I", $here,
    "-Wall", "-Wno-unused-parameter", "-Wno-unused-function", "-Wno-microsoft-cast",
    "-Wno-unknown-pragmas", "-Wno-ignored-pragma-intrinsic", "-Wno-pointer-to-int-cast",
    "-Wno-int-to-pointer-cast", "-Wno-pedantic"
)

$objs = @()
foreach ($src in @("ScreenLinkVirtualHid.c", "compat\stubs.c")) {
    $obj = Join-Path $outDir ((Split-Path $src -Leaf) -replace '\.c$', '.obj')
    Write-Host "  CC  $src"
    & $Zig cc @commonFlags -c $src -o $obj
    if ($LASTEXITCODE -ne 0) { throw "编译失败：$src" }
    $objs += $obj
}

if ($CompileOnly) {
    Write-Host "编译完成（--CompileOnly，不链接）"
    exit 0
}

# ---------------------------------------------------------------------
# 链接
# ---------------------------------------------------------------------
Write-Host "== 链接 =="

$libs = @(
    (Join-Path $wdkLib "10.0.28000.0\km\x64\ntoskrnl.lib"),
    (Join-Path $wdkLib "10.0.28000.0\km\x64\vhfkm.lib"),
    # /GS 的栈保护支持库（提供 __security_cookie 等）
    (Join-Path $wdkLib "10.0.28000.0\km\x64\BufferOverflowK.lib"),
    (Join-Path $wdkLib "wdf\kmdf\x64\1.33\wdfdriverentry.lib"),
    (Join-Path $wdkLib "wdf\kmdf\x64\1.33\wdfldr.lib")
)
foreach ($l in $libs) {
    if (-not (Test-Path $l)) { throw "找不到库：$l" }
}

$sys = Join-Path $outDir "ScreenLinkVirtualHid.sys"
# 入口点同样是 FxDriverEntry —— 理由见 build-msvc.ps1 里的注释。
& $Zig cc @commonFlags -nostdlib `
    "-Wl,--entry,FxDriverEntry" "-Wl,--subsystem,native" `
    @objs @libs -o $sys
if ($LASTEXITCODE -ne 0) { throw "链接失败" }

Write-Host ("  生成 {0}（{1:N1} KB）" -f $sys, ((Get-Item $sys).Length / 1KB))

# ---------------------------------------------------------------------
# 签名
# ---------------------------------------------------------------------
if ($NoSign) {
    Write-Host "跳过签名（-NoSign）"
    exit 0
}

Write-Host "== 签名 =="

$caName   = "ScreenLink Virtual HID Root"
$certName = "ScreenLink Virtual HID Test"
$pfxPath  = Join-Path $outDir "ScreenLinkVirtualHid.pfx"
$cerPath  = Join-Path $outDir "ScreenLinkVirtualHid.cer"

# ---------------------------------------------------------------------------
# 证书：必须是 **两级** 结构
#
#   根证书（CA=true，装进「受信任的根证书颁发机构」）
#     └─ 签发者证书（CA=false，带"代码签名"EKU，用来签 .sys）
#
# 为什么不能只用一张自签名证书（2026-12-03 踩了一整天）：
#   * 一张自签名证书（CA=true）直接签驱动 → 内核拒：
#       "A certificate's basic constraint extension has not been observed."
#     （其实是"叶子证书不该是 CA"）
#   * 一张 CA=false 的叶子证书自己签 → 链建不起来：
#       "file hash could not be found on the system"
#
# 而且基本约束扩展必须**标记为 critical**（RFC 5280 对 CA 证书的要求）。
#
# 证书的生成交给 MfTest（.NET 8）：
#   * .NET Framework 的 CertificateRequest.Create() 返回的证书**不带私钥**，
#     导出的 PFX 里没有私钥，signtool 会说
#     "No certificates were found that met all the given criteria"；
#   * .NET 8 有 CopyWithPrivateKey()，能正确挂上私钥。
# ---------------------------------------------------------------------------
$MfTest = Join-Path (Split-Path -Parent (Split-Path -Parent $here)) "windows\MfTest\bin\Release\net8.0-windows10.0.19041.0\win-x64\MfTest.exe"
if (-not (Test-Path $MfTest)) {
    Write-Warning "找不到 MfTest.exe（$MfTest），请先编译 MfTest"
}

# 旧的证书全清掉（结构不对的证书留着只会添乱）
foreach ($storeName in @("My", "Root", "TrustedPublisher")) {
    Get-ChildItem "Cert:\LocalMachine\$storeName" -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -eq "CN=$certName" -or $_.Subject -eq "CN=$caName" } |
        ForEach-Object { Remove-Item $_.PSPath -Force -ErrorAction SilentlyContinue }
}

if ($MfTest -and (Test-Path $MfTest)) {
    Write-Host "  生成两级证书（根 CA + 签发者）..."
    & $MfTest cert "CN=$caName" "CN=$certName" $pfxPath $cerPath "screenlink" 2>&1 |
        ForEach-Object { "    $_" }
    if ($LASTEXITCODE -ne 0) { throw "生成证书失败" }
} else {
    throw "缺少 MfTest.exe，无法生成证书"
}

# ---- 签名 .sys（用 signtool，PowerShell 的 Set-AuthenticodeSignature 会因为
#      叶子证书结构判定失败而不肯签）----
$signtool = Get-ChildItem $CacheDir -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like "*x64*" } |
            Select-Object -First 1 -ExpandProperty FullName
if (-not $signtool) { throw "找不到 signtool.exe" }

Write-Host "  签名 .sys ..."
& $signtool sign /fd sha256 /f $pfxPath /p screenlink /a $sys 2>&1 |
    Select-String "Successfully signed|Error" | ForEach-Object { "    $($_.Line.Trim())" }

$sig = Get-AuthenticodeSignature -FilePath $sys
if ($sig.Status -ne "Valid") {
    Write-Warning "签名状态：$($sig.Status)  $($sig.StatusMessage)"
} else {
    Write-Host "  签名 OK（$($sig.SignerCertificate.Thumbprint)）"
}

Write-Host "== 完成 =="
Write-Host "驱动：$sys"
Write-Host "证书：$pfxPath"
