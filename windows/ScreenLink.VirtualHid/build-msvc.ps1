<#
    build-msvc.ps1 —— 用 MSVC（cl.exe / link.exe）+ WDK 编译 ScreenLink 虚拟 HID 驱动

    为什么换掉 zig/MinGW（2026-12-04）
    --------------------------------
    MinGW/LLD 产出的镜像里有**特性为 0 的节**（_guard_c / _guard_d / .retplne / memset_），
    内核在 MmLoadSystemImage → MiVerifyImageHeader 阶段就把它拒了，
    表现为 `sc start` 报 487（0xC000026C STATUS_DRIVER_UNABLE_TO_LOAD），根本走不到 DriverEntry。

    换成 MSVC + WDK 的标准工具链：PE 头、节区属性、导入表都是内核最熟悉的样子，
    而且 dumpbin 能把节区特性直接打出来，出问题一眼看得见。

    工具链来源（按优先级）
    ----------------------
      1. 系统安装的 Windows Kits（`C:\Program Files (x86)\Windows Kits\10`）—— 首选
      2. `%TEMP%\screenlink-wdk` 里的 NuGet 版 WDK/SDK（-UseNugetWdk 强制用这个）

    用法
    ----
        powershell -ExecutionPolicy Bypass -File build-msvc.ps1
        powershell -ExecutionPolicy Bypass -File build-msvc.ps1 -Target Minimal
        powershell -ExecutionPolicy Bypass -File build-msvc.ps1 -VerifyOnly
        powershell -ExecutionPolicy Bypass -File build-msvc.ps1 -VerifyOnly -Path out\ScreenLinkVirtualHid.sys.bak
        powershell -ExecutionPolicy Bypass -File build-msvc.ps1 -NoSign
#>
[CmdletBinding()]
param(
    [ValidateSet("VirtualHid", "Minimal")]
    [string] $Target = "VirtualHid",

    # 必须和 INF 里的 KmdfLibraryVersion、以及目标系统上 Wdf01000.sys 的
    # 主次版本一致。26100 上的运行时是 1.35，所以这里用 1.35。
    [string] $KmdfVersion = "1.35",

    [switch] $UseNugetWdk,

    # 只校验 PE（节区特性 / 导入表 / 入口点），不编译
    [switch] $VerifyOnly,

    # 校验任意 PE 文件（配合 -VerifyOnly）
    [string] $Path,

    [switch] $NoSign
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir = $here
$outDir = Join-Path $here "out"
$srcFile = "ScreenLinkVirtualHid.c"
$sysName = "ScreenLinkVirtualHid.sys"

if ($Target -eq "Minimal") {
    $srcDir = Join-Path $here "minimal"
    $outDir = Join-Path $srcDir "out"
    $srcFile = "ScreenLinkMinimal.c"
    $sysName = "ScreenLinkMinimal.sys"
}

New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$sys = Join-Path $outDir $sysName
$objName = ($sysName -replace "\.sys$", ".obj")
$pdbName = ($sysName -replace "\.sys$", ".pdb")

# ---------------------------------------------------------------------
# 工具链定位
# ---------------------------------------------------------------------
function Find-VcVars {
    # 首选 vswhere（安装器跑完之后才有）
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $paths = & $vswhere -latest -products * `
            -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
            -property installationPath 2>$null
        foreach ($p in @($paths)) {
            if (-not $p) { continue }
            $vc = Join-Path $p "VC\Auxiliary\Build\vcvars64.bat"
            if (Test-Path $vc) { return $vc }
        }
    }

    # 兜底：直接扫常见安装位置（vswhere 还没装好 / 组件 ID 对不上时）
    $roots = @(
        (Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio"),
        (Join-Path $env:ProgramFiles "Microsoft Visual Studio")
    )
    $found = @()
    foreach ($r in $roots) {
        if (-not (Test-Path $r)) { continue }
        $found += Get-ChildItem $r -Recurse -Depth 5 -Filter "vcvars64.bat" -ErrorAction SilentlyContinue |
                  Where-Object { $_.FullName -like "*\VC\Auxiliary\Build\*" }
    }
    if ($found.Count -gt 0) {
        return ($found | Sort-Object FullName -Descending | Select-Object -First 1).FullName
    }
    return $null
}

function Import-VcEnv {
    param([string] $VcVars)
    $lines = & cmd.exe /c "`"$VcVars`" >nul 2>&1 && set"
    foreach ($l in $lines) {
        if ($l -match "^([^=]+)=(.*)$") {
            [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2], "Process")
        }
    }
}

function Find-SystemWdk {
    param([string] $Kmdf)
    $kits = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10"
    $incRoot = Join-Path $kits "Include"
    if (-not (Test-Path $incRoot)) { return $null }
    foreach ($v in (Get-ChildItem $incRoot -Directory | Sort-Object Name -Descending)) {
        $inc = $v.FullName
        $libKm = Join-Path $kits "Lib\$($v.Name)\km\x64"
        if (-not (Test-Path (Join-Path $inc "km\ntddk.h"))) { continue }
        if (-not (Test-Path (Join-Path $libKm "ntoskrnl.lib"))) { continue }

        # KMDF 的头/库在不同 WDK 打包方式下放在两个位置之一：
        #   Include\<ver>\wdf\kmdf\<ver>  或  Include\wdf\kmdf\<ver>
        #   Lib\<ver>\wdf\kmdf\x64\<ver> 或  Lib\wdf\kmdf\x64\<ver>
        # （实测 10.0.26100 的库在 Lib\wdf\kmdf\x64\<ver>，头在 Include\<ver>\wdf\kmdf\<ver>）
        $incWdf = $null
        foreach ($c in @((Join-Path $inc "wdf\kmdf\$Kmdf"), (Join-Path $kits "Include\wdf\kmdf\$Kmdf"))) {
            if (Test-Path (Join-Path $c "wdf.h")) { $incWdf = $c; break }
        }
        $libWdf = $null
        foreach ($c in @((Join-Path $kits "Lib\$($v.Name)\wdf\kmdf\x64\$Kmdf"), (Join-Path $kits "Lib\wdf\kmdf\x64\$Kmdf"))) {
            if (Test-Path (Join-Path $c "wdfdriverentry.lib")) { $libWdf = $c; break }
        }
        if (-not $incWdf -or -not $libWdf) { continue }

        return [pscustomobject]@{
            Name      = "Windows Kits $($v.Name)"
            IncKm     = (Join-Path $inc "km")
            IncShared = (Join-Path $inc "shared")
            IncUm     = (Join-Path $inc "um")
            IncWdf    = $incWdf
            LibKm     = $libKm
            LibWdf    = $libWdf
            Tools     = (Join-Path $kits "bin\$($v.Name)\x64")
            KitsRoot  = $kits
        }
    }
    return $null
}
function Find-NugetWdk {
    param([string] $Kmdf)
    $cache = Join-Path $env:TEMP "screenlink-wdk"
    if (-not (Test-Path $cache)) { return $null }
    $wdk = Get-ChildItem $cache -Directory -Filter "microsoft.windows.wdk.x64.*" |
           Sort-Object Name -Descending | Select-Object -First 1
    $sdk = Get-ChildItem $cache -Directory -Filter "microsoft.windows.sdk.cpp.*" |
           Sort-Object Name -Descending | Select-Object -First 1
    if (-not $wdk -or -not $sdk) { return $null }

    $wdkInc = Join-Path $wdk.FullName "c\Include"
    $wdkLib = Join-Path $wdk.FullName "c\Lib"
    $kmDir = Get-ChildItem $wdkInc -Directory -Filter "10.0.*" |
             Sort-Object Name -Descending | Select-Object -First 1
    $sdkInc = Get-ChildItem (Join-Path $sdk.FullName "c\Include") -Directory -Filter "10.0.*" |
              Sort-Object Name -Descending | Select-Object -First 1
    if (-not $kmDir -or -not $sdkInc) { return $null }

    $libKm = Join-Path $wdkLib "$($kmDir.Name)\km\x64"
    $libWdf = Join-Path $wdkLib "wdf\kmdf\x64\$Kmdf"
    if (-not (Test-Path (Join-Path $libKm "ntoskrnl.lib"))) { return $null }
    if (-not (Test-Path (Join-Path $libWdf "wdfdriverentry.lib"))) { return $null }

    return [pscustomobject]@{
        Name      = "NuGet WDK $($kmDir.Name)"
        IncKm     = (Join-Path $kmDir.FullName "km")
        IncShared = (Join-Path $sdkInc.FullName "shared")
        IncUm     = (Join-Path $sdkInc.FullName "um")
        IncWdf    = (Join-Path $wdkInc "wdf\kmdf\$Kmdf")
        LibKm     = $libKm
        LibWdf    = $libWdf
        Tools     = (Join-Path $wdk.FullName "c\tools\$($kmDir.Name)\x64")
        KitsRoot  = $null
    }
}

function Find-Signtool {
    param($Wdk)
    $cands = @()
    if ($Wdk -and $Wdk.Tools) { $cands += (Join-Path $Wdk.Tools "signtool.exe") }
    if ($Wdk -and $Wdk.KitsRoot) {
        $cands += (Get-ChildItem (Join-Path $Wdk.KitsRoot "bin") -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
                   Where-Object { $_.FullName -like "*x64*" } | Select-Object -First 1 -ExpandProperty FullName)
    }
    $cands += (Get-ChildItem (Join-Path $env:TEMP "screenlink-wdk") -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
               Where-Object { $_.FullName -like "*x64*" } | Select-Object -First 1 -ExpandProperty FullName)
    foreach ($c in $cands) { if ($c -and (Test-Path $c)) { return $c } }
    return $null
}

# ---------------------------------------------------------------------
# PE 校验：节区特性 / 入口点 / 子系统 / 导入表
# ---------------------------------------------------------------------
function Show-Pe {
    param([string] $File)

    if (-not (Test-Path $File)) { throw "文件不存在：$File" }
    Write-Host ""
    Write-Host "== PE 校验：$File =="
    Write-Host ("  大小 {0:N1} KB" -f ((Get-Item $File).Length / 1KB))

    $hdr = (& dumpbin.exe /headers $File 2>&1 | Out-String)
    $lines = $hdr -split "`r?`n"

    Write-Host "  -- 关键头字段 --"
    foreach ($l in $lines) {
        if ($l -match "machine \(|entry point \(|subsystem \(|DLL characteristics|SectionAlignment|FileAlignment|SizeOfImage|checksum") {
            Write-Host ("    " + $l.Trim())
        }
    }

    # 节区表：dumpbin 每个节最后一行是 "XXXXXXXX flags"，后面跟着属性名
    $sections = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match "^\s*([0-9A-Fa-f]{1,8}) flags\s*$") {
            $flags = $Matches[1]
            $desc = @()
            for ($j = $i + 1; $j -lt [Math]::Min($i + 5, $lines.Count); $j++) {
                $t = $lines[$j].Trim()
                if ($t -and $t -notmatch "flags" -and $lines[$j] -match "^\s{6,}") { $desc += $t } else { break }
            }
            $name = "?"
            for ($k = $i - 1; $k -ge 0; $k--) {
                if ($lines[$k] -match "^\s+(\S+) name\s*$") { $name = $Matches[1]; break }
                if ($lines[$k] -match "SECTION HEADER") { break }
            }
            $sections += [pscustomobject]@{ Name = $name; Flags = $flags; Desc = ($desc -join ", ") }
        }
    }

    Write-Host "  -- 节区特性 --"
    if ($sections.Count -eq 0) {
        Write-Host "    （没解析出节区表，dumpbin 输出格式可能变了）"
    } else {
        foreach ($s in $sections) {
            Write-Host ("    {0,-12} {1}  {2}" -f $s.Name, $s.Flags, $s.Desc)
        }
    }

    $bad = @($sections | Where-Object { $_.Flags.TrimStart("0") -eq "" })
    if ($bad.Count -gt 0) {
        Write-Warning ("  ⚠ 特性为 0 的节：{0}（内核会拒绝这种镜像）" -f (($bad | ForEach-Object { $_.Name }) -join ", "))
    } elseif ($sections.Count -gt 0) {
        Write-Host "  ✅ 没有特性为 0 的节"
    }

    Write-Host "  -- 导入表 --"
    $imp = (& dumpbin.exe /imports $File 2>&1 | Out-String)
    foreach ($l in ($imp -split "`r?`n")) {
        $t = $l.Trim()
        if (-not $t) { continue }
        if ($t -match "^[A-Za-z0-9_\.\-]+\.(exe|dll|sys)$" -or $t -match "^[0-9A-Fa-f]{4,} +[A-Za-z_]") {
            Write-Host ("    " + $t)
        }
    }
}

# ---------------------------------------------------------------------
# 只校验模式
# ---------------------------------------------------------------------
if ($VerifyOnly) {
    $vcvars = Find-VcVars
    if (-not $vcvars) { throw "找不到 MSVC（需要 cl.exe / dumpbin.exe）" }
    Import-VcEnv -VcVars $vcvars
    $peFile = if ($Path) { $Path } else { $sys }   # 不能叫 $target：变量名不区分大小写，会撞上 $Target 参数的 ValidateSet
    Show-Pe -File $peFile
    return
}

# ---------------------------------------------------------------------
# 1. MSVC
# ---------------------------------------------------------------------
Write-Host "== MSVC =="
$vcvars = Find-VcVars
if (-not $vcvars) {
    throw ("找不到 MSVC。先装 Build Tools：" + [Environment]::NewLine +
           "  winget install --id Microsoft.VisualStudio.2022.BuildTools --override `"--quiet --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended`"")
}
Write-Host "  $vcvars"
Import-VcEnv -VcVars $vcvars
$clCmd = Get-Command cl.exe -ErrorAction SilentlyContinue
if (-not $clCmd) { throw "vcvars64 之后 PATH 里还是没有 cl.exe" }
Write-Host "  cl.exe: $($clCmd.Source)"

# ---------------------------------------------------------------------
# 2. WDK
# ---------------------------------------------------------------------
Write-Host "== WDK =="
$wdk = $null
if (-not $UseNugetWdk) { $wdk = Find-SystemWdk -Kmdf $KmdfVersion }
if (-not $wdk) { $wdk = Find-NugetWdk -Kmdf $KmdfVersion }
if (-not $wdk) {
    throw "找不到 WDK：系统 Windows Kits 和 %TEMP%\screenlink-wdk 都没有 km 头文件 + KMDF $KmdfVersion 库"
}
Write-Host "  $($wdk.Name)"
Write-Host "  km      : $($wdk.IncKm)"
Write-Host "  wdf     : $($wdk.IncWdf)"
Write-Host "  lib(km) : $($wdk.LibKm)"

# 注意：**追加**到 vcvars 设好的 INCLUDE / LIB，而不是覆盖 ——
# 覆盖会把 MSVC CRT 的 include（excpt.h 等）和 SDK 的 ucrt 一起丢掉，
# 表现为 wdm.h(56): fatal error C1083: 无法打开包括文件 "excpt.h"。
# WDK 目录放最前面，保证内核头文件优先于 SDK 里的用户态同名头。
$env:INCLUDE = (@($wdk.IncKm, $wdk.IncWdf, $wdk.IncShared, $wdk.IncUm) + @($env:INCLUDE -split ";" | Where-Object { $_ })) -join ";"
$env:LIB = (@($wdk.LibKm, $wdk.LibWdf) + @($env:LIB -split ";" | Where-Object { $_ })) -join ";"

# ---------------------------------------------------------------------
# 3. 编译（cwd 切到 out，用相对路径，避免路径带空格时 cl/link 参数被拆开）
# ---------------------------------------------------------------------
Push-Location $outDir
try {
    Write-Host "== 编译 =="
    $relSrc = "..\$srcFile"
    $clArgs = @(
        # 原来这里的 /Gs- /GS- 关掉了内核栈保护，但这个驱动要处理用户态
        # 送进来的 HID 缓冲区，栈保护必须留着（/GS 默认就开着，别加 '-'）。
        "/nologo", "/utf-8", "/W4", "/Gy", "/kernel", "/Zl",
        "/D_AMD64_", "/DAMD64", "/D_X86_AMD64_", "/DUNICODE", "/D_UNICODE",
        "/Zi", "/Fd$pdbName",
        "/c", $relSrc, "/Fo$objName"
    )
    & cl.exe @clArgs
    if ($LASTEXITCODE -ne 0) { throw "编译失败" }

    Write-Host "== 链接 =="
    $libs = @("ntoskrnl.lib", "hal.lib", "BufferOverflowK.lib")
    if ($Target -eq "VirtualHid") { $libs += "vhfkm.lib" }
    $libs += @("wdfdriverentry.lib", "wdfldr.lib")

    $linkArgs = @(
        # ⚠️ 入口点必须是 FxDriverEntry，不是 DriverEntry。
        #
        # KMDF 驱动不是从 DriverEntry 启动的：wdfdriverentry.lib 提供了
        # FxDriverEntry → FxDriverEntryWorker → WdfVersionBind → 然后才调
        # 我们的 DriverEntry。WdfVersionBind 这一步负责把 WdfFunctions_01033
        # 这张函数表填上。
        #
        # 如果 /entry 写成 DriverEntry，内核会跳过 FxDriverEntryWorker，
        # 函数表保持 NULL；第一次调 WdfXxx 就是 call [0+offset] →
        # 0x7E SYSTEM_THREAD_EXCEPTION_NOT_HANDLED (c0000005)。
        "/nologo", "/driver", "/subsystem:native", "/entry:FxDriverEntry",
        "/incremental:no",
        "/debug", "/out:$sysName",
        $objName
    ) + $libs
    & link.exe @linkArgs
    if ($LASTEXITCODE -ne 0) { throw "链接失败" }
}
finally {
    Pop-Location
}

Write-Host ("  生成 {0}（{1:N1} KB）" -f $sys, ((Get-Item $sys).Length / 1KB))

# ---------------------------------------------------------------------
# 4. 校验
# ---------------------------------------------------------------------
Show-Pe -File $sys

# ---------------------------------------------------------------------
# 5. 签名（复用 out\ScreenLinkVirtualHid.pfx，密码 screenlink）
# ---------------------------------------------------------------------
if ($NoSign) {
    Write-Host "跳过签名（-NoSign）"
} else {
    Write-Host "== 签名 =="
    $pfx = Join-Path $here "out\ScreenLinkVirtualHid.pfx"
    if (-not (Test-Path $pfx)) {
        Write-Warning "找不到证书 $pfx —— 先跑一次原来的 build.ps1 生成两级证书，或用 MfTest cert 生成"
    } else {
        $signtool = Find-Signtool -Wdk $wdk
        if (-not $signtool) {
            Write-Warning "找不到 signtool.exe，跳过签名"
        } else {
            Write-Host "  $signtool"
            & $signtool sign /fd sha256 /f $pfx /p screenlink /a $sys 2>&1 |
                Select-String "Successfully signed|Error|error" |
                ForEach-Object { "    " + $_.Line.Trim() }
            $sig = Get-AuthenticodeSignature -FilePath $sys
            if ($sig.Status -eq "Valid") {
                Write-Host "  签名 OK（$($sig.SignerCertificate.Thumbprint)）"
            } else {
                Write-Warning "  签名状态：$($sig.Status)  $($sig.StatusMessage)"
            }
        }
    }
}

Write-Host ""
Write-Host "== 完成 =="
Write-Host "驱动：$sys"
Write-Host "下一步：把新 .sys 打进驱动包（inf2cat + signtool + pnputil），再用 devcon 建 root 设备节点"
