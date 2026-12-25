# build-installer.ps1 —— 产出真正的安装包 installer\output\ScreenLink-Setup-<版本>.exe
#
# 做的事：
#   1. dotnet publish 出 服务 / 代理 / 界面 三件套（单文件）
#   2. 复制 platform-tools（adb）、图标、可选的虚拟 HID 驱动包
#   3. 调 Inno Setup 的 ISCC 编译 setup.exe
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
#   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Rid win-arm64 -SkipPublish
param(
    [string] $Rid = '',
    [switch] $SkipPublish
)

$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$here    = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo    = Split-Path -Parent $here
$stage   = Join-Path $here 'staging'
$outDir  = Join-Path $here 'output'

function Say($m) { Write-Host "[*] $m" -ForegroundColor Cyan }
function Ok($m)  { Write-Host "[OK] $m" -ForegroundColor Green }
function Warn($m){ Write-Host "[!] $m" -ForegroundColor Yellow }

if (-not $Rid) {
    switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
        'Arm64' { $Rid = 'win-arm64' }
        'X86'   { $Rid = 'win-x86' }
        default { $Rid = 'win-x64' }
    }
}
Say "目标架构: $Rid"

# ---------- 1. publish ----------
if (-not $SkipPublish) {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null

    $projects = @(
        @{ Name = 'ScreenLink.Service';  Dir = 'windows\ScreenLink.Service' },
        @{ Name = 'ScreenLink.Agent';    Dir = 'windows\ScreenLink.Agent' },
        @{ Name = 'ScreenLink.Windows';  Dir = 'windows\ScreenLink.Windows' }
    )
    foreach ($p in $projects) {
        $proj = Join-Path $repo (Join-Path $p.Dir ($p.Name + '.csproj'))
        Say "发布 $($p.Name) ..."
        & dotnet publish $proj -c Release -r $Rid --self-contained false `
            -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false `
            -o $stage -v q --nologo 2>&1 | Select-String "error" | Select-Object -First 3 |
            ForEach-Object { Warn $_.Line.Trim() }
        if ($LASTEXITCODE -ne 0) { throw "发布 $($p.Name) 失败（exit=$LASTEXITCODE）" }
    }

    # adb（platform-tools）
    $adbSrc = if ($env:SCREENLINK_PLATFORM_TOOLS) { $env:SCREENLINK_PLATFORM_TOOLS } else { Join-Path $repo 'tools\platform-tools' }
    if (Test-Path $adbSrc) {
        Say "复制 platform-tools ..."
        Copy-Item $adbSrc (Join-Path $stage 'tools\platform-tools') -Recurse -Force
    } else {
        Warn "仓库里没有 tools\platform-tools（adb）——安装后需要在设置里指定 adb 路径"
    }

    # 快捷方式图标（多尺寸 .ico）
    $icon = Join-Path $repo 'windows\ScreenLink.Windows.Core\Assets\screenlink.ico'
    if (Test-Path $icon) { Copy-Item $icon (Join-Path $stage 'screenlink.ico') -Force }

    # 可选：虚拟 HID 驱动包（UMDF 2.0 HID miniport / mshidumdf 路线）
    #
    # 产物目录里有：ScreenLinkHidUmdf.dll + screenlinkhidumdf.inf + ScreenLinkHidUmdf.cat
    # （三个都必须带上：.cat 是签名清单，缺了 SetupAPI 拒绝安装）。
    #
    # ⚠️ 目录名保持 vhf 是历史包袱（ScreenLink.iss 里 Tasks/Files/Check
    #    都写死 staging\vhf），但它现在已经**不是 VHF 驱动**了 ——
    #    是 MsHidUmdf + 我们的 UMDF miniport。改目录名要同步改 .iss。
    $hid = Join-Path $repo 'windows\ScreenLink.VirtualHidUmdf\out'
    if (Test-Path (Join-Path $hid 'screenlinkhidumdf.inf')) {
        Say "复制虚拟 HID 驱动包（可选组件）..."
        # ⚠️ 只拷白名单文件，不用 -Recurse 整目录拷。
        #    ScreenLinkHidUmdf.cer 是根 CA 公钥（可选），带上后目标机可直接信任无需重签。
        $hidFiles = @('ScreenLinkHidUmdf.dll', 'screenlinkhidumdf.inf', 'ScreenLinkHidUmdf.cat')
        $hidOptional = @('ScreenLinkHidUmdf.cer')
        $dstVhf = Join-Path $stage 'vhf'
        New-Item -ItemType Directory -Force -Path $dstVhf | Out-Null
        foreach ($n in $hidFiles) {
            $s = Join-Path $hid $n
            if (Test-Path $s) { Copy-Item $s (Join-Path $dstVhf $n) -Force }
            else { Warn "驱动包缺少 $n" }
        }
        foreach ($n in $hidOptional) {
            $s = Join-Path $hid $n
            if (Test-Path $s) { Copy-Item $s (Join-Path $dstVhf $n) -Force }
        }
        $allowed = $hidFiles + $hidOptional
        $extra = Get-ChildItem $hid -File | Where-Object { $_.Name -notin $allowed }
        if ($extra) {
            Warn ("out\ 里有非预期文件（不会被打包）: " + (($extra | ForEach-Object { $_.Name }) -join ', '))
        }
    }
    else {
        Warn "虚拟 HID 驱动包还没构建（windows\ScreenLink.VirtualHidUmdf\build-umdf.ps1）"
    }

    # 可选：虚拟显示器驱动包（IddCx / MIT Virtual Display Driver）
    # 打包进 staging\vdd\，安装器勾选「虚拟显示器驱动」后在安装过程中自动静默装好，
    # 未勾选时也会留到 {app}\vdd\ 供用户在界面里一键自动安装。
    $vdd = Join-Path $repo 'windows\ScreenLink.VirtualDisplay\out'
    if (Test-Path $vdd) {
        $vddInf = Get-ChildItem $vdd -Filter '*.inf' -File -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($vddInf) {
            Say "复制虚拟显示器驱动包（vdd\）..."
            $dstVdd = Join-Path $stage 'vdd'
            New-Item -ItemType Directory -Force -Path $dstVdd | Out-Null
            foreach ($f in (Get-ChildItem $vdd -File)) {
                Copy-Item $f.FullName (Join-Path $dstVdd $f.Name) -Force
            }
        }
    }
    else {
        Warn "未找到内置虚拟显示器驱动包（windows\ScreenLink.VirtualDisplay\out）"
    }
}

# ---------- 2. 找 ISCC ----------
$iscc = Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $iscc) {
    foreach ($c in @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe")) {
        if (Test-Path $c) { $iscc = Get-Item $c; break }
    }
}
if (-not $iscc) {
    Warn "找不到 Inno Setup 的 ISCC.exe。先装：winget install --id JRSoftware.InnoSetup -e"
    exit 1
}
Say "ISCC: $($iscc.FullName)"

# ---------- 3. 编译 ----------
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
Push-Location $here
# ---- 版本号：和 MSI 一样从 ScreenLink.Windows.csproj 读（单一来源）----
$csproj = Join-Path $repo 'windows\ScreenLink.Windows\ScreenLink.Windows.csproj'
$version = '0.0.0'
$m = Select-String -Path $csproj -Pattern '<Version>([^<]+)</Version>' | Select-Object -First 1
if ($m) { $version = $m.Matches[0].Groups[1].Value.Trim() }
Say "AppVersion: $version"

& $iscc.FullName "/DAppVersion=$version" "ScreenLink.iss" 2>&1 | ForEach-Object { "  $($_.ToString().Trim())" }
$rc = $LASTEXITCODE
Pop-Location
if ($rc -ne 0) { throw "ISCC 编译失败（exit=$rc）" }

Get-ChildItem $outDir -Filter "*.exe" | ForEach-Object {
    Ok ("安装包: " + $_.FullName + "  " + [math]::Round($_.Length/1MB,1) + " MB")
}
