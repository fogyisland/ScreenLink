# build-up.ps1 —— 产出可分发的成品到 UP\（Windows + Android 各一个目录）
#
# 和 installer\build-installer.ps1 的区别：
#   * 那个产出的是**安装包**（Setup.exe，用户双击安装到 Program Files）
#   * 这个产出的是**免安装的绿色版**（解压即用，适合自己用 / 给同事试用）
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File tools\build-up.ps1
#   powershell -ExecutionPolicy Bypass -File tools\build-up.ps1 -Rid win-arm64
#   powershell -ExecutionPolicy Bypass -File tools\build-up.ps1 -SkipWindows -SkipAndroid
#
# 产出：
#   UP\Windows\   三件套 + adb + 图标（约 8 MB）
#   UP\android\   app-release.apk（约 0.9 MB）
#
# ────────────────────────────────────────────────────────────────
# 为什么是「一个大目录 + 共享 DLL」而不是「三个单文件 exe」
# ────────────────────────────────────────────────────────────────
# 实测（2026-12-06，同一台机器）：
#
#   方案                          体积      文件数   界面启动   内存
#   3×单文件（TFM 带 SDK 版本）   85.8 MB    4       —          —
#   3×单文件（TFM 去掉版本）      12.7 MB    4       0.88 s     121 MB
#   共享目录（TFM 去掉版本）       6.5 MB   55       0.94 s     121 MB
#   自包含共享目录                147.7 MB  287       —          —
#
# 选「共享目录」的理由：
#   * 体积 6.5 MB vs 12.7 MB —— 省一半。三个 exe 共用 ScreenLink.Windows.Core.dll
#     和 Vortice/SharpGen 那堆 DLL，单文件模式会各拷一份。
#   * 启动速度一样（0.94 s vs 0.88 s，都在噪声范围内）。单文件首次运行要往
#     %TEMP%\.net\ 解包，第二次才快。
#   * 磁盘占用：单文件那 3 个 exe 各 3~5 MB，加起来 12.7 MB；共享目录只有
#     一份 Core.dll（594 KB）+ 各 148 KB 的壳 exe。
#   * 唯一的代价是「文件数多」（55 个），但这是一次性解压，用户根本不看目录。
#
# 为什么**不能**合成一个 exe：
#   Windows 服务（Session 0）必须通过 CreateProcessAsUser 在**用户会话**里
#   启动 Agent 和界面 —— 那是两个独立进程，且必须跨会话。合成就没法工作。
#   三个 exe 是架构决定的，不是懒得合并。

param(
    [string] $Rid = '',
    [string] $OutDir = '',
    [switch] $SkipWindows,
    [switch] $SkipAndroid,
    [switch] $SelfContained   # 自带 .NET 运行时（147 MB，只有目标机没装 .NET 时才需要）
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $here
if (-not $OutDir) { $OutDir = Join-Path $repo 'UP' }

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

$winDir = Join-Path $OutDir 'Windows'
$andDir = Join-Path $OutDir 'android'

Write-Host ""
Say "目标架构: $Rid"
Say "输出目录: $OutDir"
if ($SelfContained) { Warn "自包含模式：产物约 150 MB（目标机不需要装 .NET）" }
Write-Host ""

# ══════════════════════════════════════════════════════════════
# 1. Windows
# ══════════════════════════════════════════════════════════════
if (-not $SkipWindows) {
    if (Test-Path $winDir) { Remove-Item $winDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $winDir | Out-Null

    # 三个项目发布到**同一个目录**，这样 Core.dll 只留一份
    $projects = @(
        @{ Name = 'ScreenLink.Service'; Dir = 'ScreenLink.Service'; What = 'Windows 服务（Session 0）' },
        @{ Name = 'ScreenLink.Agent';   Dir = 'ScreenLink.Agent';   What = '采集代理（交互式会话）' },
        @{ Name = 'ScreenLink.Windows'; Dir = 'ScreenLink.Windows'; What = '设置界面 + 托盘' }
    )

    $scFlag = if ($SelfContained) { 'true' } else { 'false' }
    foreach ($p in $projects) {
        Say "发布 $($p.What) ..."
        $proj = Join-Path $repo ("windows\" + $p.Dir + "\" + $p.Name + ".csproj")
        & dotnet publish $proj -c Release -r $Rid --self-contained $scFlag `
            -p:PublishSingleFile=false `
            -p:DebugType=none -p:DebugSymbols=false `
            -o $winDir -v q --nologo 2>&1 |
            Select-String ": error" | Select-Object -First 3 |
            ForEach-Object { Write-Host ("      " + $_.Line.Trim()) -ForegroundColor Red }
        if ($LASTEXITCODE -ne 0) { throw "发布 $($p.Name) 失败（exit=$LASTEXITCODE）" }
    }

    # ---- adb：只留运行必需的三个文件 ----
    # fastboot / sqlite3 / mke2fs 那些是刷机工具，投屏用不到，白占 6 MB
    # adb 来源：仓库 tools\platform-tools，或环境变量 SCREENLINK_PLATFORM_TOOLS 指向的目录
    $ptSrc = if ($env:SCREENLINK_PLATFORM_TOOLS) { $env:SCREENLINK_PLATFORM_TOOLS } else { Join-Path $repo 'tools\platform-tools' }
    if (Test-Path $ptSrc) {
        Say "复制 adb（只含运行必需的 3 个文件）..."
        $ptDst = Join-Path $winDir 'tools\platform-tools'
        New-Item -ItemType Directory -Force -Path $ptDst | Out-Null
        foreach ($f in @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll')) {
            $s = Join-Path $ptSrc $f
            if (Test-Path $s) { Copy-Item $s $ptDst -Force }
        }
        $notice = Join-Path $ptSrc 'NOTICE.txt'
        if (Test-Path $notice) { Copy-Item $notice $ptDst -Force }
    } else {
        Warn "仓库里没有 tools\platform-tools —— 装好后需要在设置里手动指定 adb 路径"
    }

    # ---- 图标（快捷方式 / 托盘备用）----
    $icon = Join-Path $repo 'windows\ScreenLink.Windows.Core\Assets\screenlink.ico'
    if (Test-Path $icon) { Copy-Item $icon (Join-Path $winDir 'screenlink.ico') -Force }

    # ---- 可选：虚拟 HID 驱动包 ----
    #
    # 这是"能在安全桌面打字"的唯一手段（SendInput 会被 SAS 过滤器拒掉）。
    # 目录名沿用 vhf（历史包袱，installer\ScreenLink.iss 里写死了），
    # 内容已经是 MsHidUmdf + 我们的 UMDF miniport，不是 VHF 了。
    #
    # ⚠️ 必须带上 .cat —— 没有它，SetupAPI 把驱动装进 DriverStore 时签名校验过不了。
    #    （安装入口是程序自己的虚拟 HID 安装器，见 ScreenLink.exe --install-hid-worker。）
    $hid = Join-Path $repo 'windows\ScreenLink.VirtualHidUmdf\out'
    if (Test-Path (Join-Path $hid 'screenlinkhidumdf.inf')) {
        Say "复制虚拟 HID 驱动包（可选组件）..."
        # ⚠️ 只拷白名单文件，不用 -Recurse 整目录拷：out\ 里混进旧名字的
        #    文件（ScreenLinkVhfUmdf.*）或 .obj/.lib 中间产物时，会静默进绿色版。
        #    ScreenLinkHidUmdf.cer 是根 CA 公钥（可选），带上后目标机可直接信任无需重签。
        $hidFiles = @('ScreenLinkHidUmdf.dll', 'screenlinkhidumdf.inf', 'ScreenLinkHidUmdf.cat')
        $hidOptional = @('ScreenLinkHidUmdf.cer')
        $dstVhf = Join-Path $winDir 'vhf'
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

    # ---- 可选：虚拟显示器驱动包（IddCx / MIT Virtual Display Driver）----
    # 随程序包内置到 vdd\ 目录，用户点击「安装虚拟显示器驱动」或「一键切换为扩展副屏」即可全自动安装。
    $vdd = Join-Path $repo 'windows\ScreenLink.VirtualDisplay\out'
    if (Test-Path $vdd) {
        $vddInf = Get-ChildItem $vdd -Filter '*.inf' -File -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($vddInf) {
            Say "复制虚拟显示器驱动包（vdd\）..."
            $dstVdd = Join-Path $winDir 'vdd'
            New-Item -ItemType Directory -Force -Path $dstVdd | Out-Null
            foreach ($f in (Get-ChildItem $vdd -File)) {
                Copy-Item $f.FullName (Join-Path $dstVdd $f.Name) -Force
            }
        }
    }
    else {
        Warn "未找到内置虚拟显示器驱动包（windows\ScreenLink.VirtualDisplay\out）"
    }

    # ---- 清理 pdb 等调试文件 ----
    Get-ChildItem $winDir -Filter *.pdb -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    $f = Get-ChildItem $winDir -File -Recurse
    $mb = ($f | Measure-Object Length -Sum).Sum / 1MB
    Ok ("Windows\   {0} 个文件，{1:N2} MB" -f $f.Count, $mb)
}

# ══════════════════════════════════════════════════════════════
# 2. Android
# ══════════════════════════════════════════════════════════════
if (-not $SkipAndroid) {
    if (Test-Path $andDir) { Remove-Item $andDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $andDir | Out-Null

    $packager = 'D:\packageAPK\package-apk.ps1'
    $dstApk = Join-Path $andDir 'ScreenLink.apk'
    if (Test-Path $packager) {
        Say "通过 D:\packageAPK 构建 APK（release）..."
        & $packager -ProjectDir (Join-Path $repo 'android') -BuildType release -OutputFile $dstApk
        if ($LASTEXITCODE -ne 0) { throw "APK 构建失败（exit=$LASTEXITCODE）" }
    }
    else {
        $javaHome = 'C:\Program Files\Eclipse Adoptium\jdk-21.0.13.10002-hotspot'
        if ((Test-Path $javaHome) -and -not $env:JAVA_HOME) {
            $env:JAVA_HOME = $javaHome
            $env:PATH = "$javaHome\bin;$env:PATH"
        }

        Say "构建 APK（release）..."
        Push-Location (Join-Path $repo 'android')
        try {
            & .\gradlew.bat :app:assembleRelease --offline 2>&1 |
                Select-String -Pattern "BUILD (SUCCESSFUL|FAILED)|error:" | Select-Object -First 5 |
                ForEach-Object { Write-Host ("      " + $_.Line.Trim()) }
            if ($LASTEXITCODE -ne 0) { throw "APK 构建失败（exit=$LASTEXITCODE）" }
        } finally { Pop-Location }

        $apk = Join-Path $repo 'android\app\build\outputs\apk\release\app-release.apk'
        if (-not (Test-Path $apk)) { throw "找不到 $apk" }
        Copy-Item $apk $dstApk -Force
    }

    $len = (Get-Item $dstApk).Length / 1MB
    Ok ("android\   ScreenLink.apk，{0:N2} MB" -f $len)
}

# ══════════════════════════════════════════════════════════════
# 3. 汇总
# ══════════════════════════════════════════════════════════════
Write-Host ""
Say "========== 完成 =========="
Get-ChildItem $OutDir -Directory | ForEach-Object {
    $files = Get-ChildItem $_.FullName -File -Recurse
    Write-Host ("  {0,-10} {1,4} 个文件  {2,8:N2} MB" -f $_.Name, $files.Count,
        (($files | Measure-Object Length -Sum).Sum / 1MB))
}
Write-Host ""