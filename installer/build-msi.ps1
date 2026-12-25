<#
.SYNOPSIS
    Builds the ScreenLink MSI installer (WiX v6).

.DESCRIPTION
    The MSI payload is ALWAYS built from a pristine `dotnet publish` output -
    never from bin\.  The three projects (Service / Agent / UI) are published
    into ONE shared directory so `ScreenLink.Windows.Core.dll` and the Vortice
    dependency tree exist exactly once (see AGENTS.md section 2.3: shared
    directory = 6.5 MB, three single-file exes = 12.7 MB).

    The following must never end up inside the MSI (they are runtime data:
    pairing records, logs, received files, adb keys):

      logs\            service/agent/ui logs
      *.log *.json     screenlink.json (the live config!) and ui.json
      *.db *.sqlite*   (reserved)
      *.pfx *.p12 *.key *.pem
      adbkey* known_hosts*

    The installer uses `Scope="perUserOrMachine"` (Windows Installer 5.0
    dual-purpose package). Per-user is the default without UAC; choosing
    per-machine in the UI sets ALLUSERS=1, clears MSIINSTALLPERUSER, targets
    Program Files, registers the Windows service, and triggers UAC elevation
    at ExecuteAction.

    The Windows service is registered ONLY for per-machine installs: a
    per-user install cannot register a service that runs as LocalSystem.

.PARAMETER Configuration
    Build configuration of the application.  Default: Release

.PARAMETER Runtime
    Runtime identifier of the publish.  Default: win-x64

.PARAMETER OutputRoot
    Directory that receives the MSI.  Default: artifacts

.PARAMETER StagingDir
    Scratch directory used for the publish output and the pruned payload.
    Default: artifacts\msi-staging

.PARAMETER PublishDir
    Reuse an existing publish output instead of publishing again.

.PARAMETER SkipPublish
    Reuse the existing publish output in the staging directory (equivalent to
    -PublishDir <staging>\publish).

.PARAMETER SkipInstallTest
    Skip the msiexec administrative-install verification of the produced MSI.

.PARAMETER PlatformToolsDir
    Where to find adb (adb.exe + AdbWinApi.dll + AdbWinUsbApi.dll + NOTICE.txt).
    Default: tools\platform-tools under the repo, or %SCREENLINK_PLATFORM_TOOLS% if set.

.PARAMETER Sign
    Authenticode-sign the produced MSI files (needs a certificate; see below).

.PARAMETER PfxPath / PfxPassword
    Code-signing certificate file (.pfx) and its password.

.PARAMETER CertThumbprint
    Alternative to -PfxPath: use a certificate already installed in the current user's
    certificate store ("My"), identified by its SHA-1 thumbprint.

.PARAMETER TimestampUrl
    RFC 3161 timestamp server used when signing. Default: http://timestamp.digicert.com
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputRoot = 'artifacts',
    [string]$StagingDir = '',
    [string]$PublishDir = '',
    [switch]$SkipPublish,
    [switch]$SkipInstallTest,
    [string]$PlatformToolsDir = '',
    [switch]$Sign,
    [string]$PfxPath = '',
    [string]$PfxPassword = '',
    [string]$CertThumbprint = '',
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repoRoot = Split-Path -Parent $PSScriptRoot
$installerDir = $PSScriptRoot
Set-Location $repoRoot

# 与绿色版共用发布负载规则。
. (Join-Path $PSScriptRoot 'ReleasePayloadRules.ps1')

function Write-Step([string]$message) {
    Write-Host ''
    Write-Host "==> $message" -ForegroundColor Cyan
}

function Fail([string]$message) {
    Write-Host "构建中止：$message" -ForegroundColor Red
    exit 1
}

# ===== 定位 WiX 编译器 =====
function Resolve-WixCommand {
    $onPath = Get-Command 'wix' -ErrorAction SilentlyContinue
    if ($onPath) {
        return $onPath.Source
    }

    $toolPath = Join-Path $env:USERPROFILE '.dotnet\tools\wix.exe'
    if (Test-Path $toolPath) {
        return $toolPath
    }

    Fail '找不到 WiX 编译器（wix）。请先安装：dotnet tool install --global wix --version 6.0.2'
}

# ===== 读取版本号 =====
$csproj = Join-Path $repoRoot 'windows\ScreenLink.Windows\ScreenLink.Windows.csproj'
if (-not (Test-Path $csproj)) {
    Fail "找不到项目文件：$csproj"
}

$version = '0.0.0'
$versionMatch = Select-String -Path $csproj -Pattern '<Version>([^<]+)</Version>' | Select-Object -First 1
if ($versionMatch) {
    $version = $versionMatch.Matches[0].Groups[1].Value.Trim()
}
if ([string]::IsNullOrWhiteSpace($version)) {
    Fail '无法从 ScreenLink.Windows.csproj 读取 <Version>。'
}
Write-Host "ScreenLink 版本：$version"

# ===== 目录规划 =====
if ([string]::IsNullOrWhiteSpace($StagingDir)) {
    $StagingDir = Join-Path $OutputRoot 'msi-staging'
}
if (-not [System.IO.Path]::IsPathRooted($StagingDir)) {
    $StagingDir = Join-Path $repoRoot $StagingDir
}

$outputRootFull = $OutputRoot
if (-not [System.IO.Path]::IsPathRooted($outputRootFull)) {
    $outputRootFull = Join-Path $repoRoot $OutputRoot
}

$msiPath = Join-Path $outputRootFull "ScreenLink-$version-$Runtime.msi"

if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    $PublishDir = Join-Path $StagingDir 'publish'
}
if (-not [System.IO.Path]::IsPathRooted($PublishDir)) {
    $PublishDir = Join-Path $repoRoot $PublishDir
}

# 收割目录（WiX 从这里 harvest）
$payloadDir = Join-Path $StagingDir 'payload'

# 部分 8.x SDK 的工作负载清单不完整会在解析阶段直接失败；
# 本项目用不到任何工作负载，关掉解析即可。
$sdkVersion = (& dotnet --version) 2>$null
$sdkMajor = 0
if ($sdkVersion -match '^(\d+)\.') {
    $sdkMajor = [int]$Matches[1]
}
$buildExtra = @()
if ($sdkMajor -lt 9) {
    $buildExtra += '-p:MSBuildEnableWorkloadResolver=false'
}

# ===== 1. 发布到全新目录 =====
#
# ⚠️ 三个项目必须发布到**同一个目录**：
#    服务（Session 0）用 AppContext.BaseDirectory 找 ScreenLink.Agent.exe，
#    界面用 AppContext.BaseDirectory 找 ScreenLink.Service.exe —— 三个 exe
#    必须在同一个文件夹里，否则服务起来找不到代理、界面装不了服务。
$projects = @(
    @{ Name = 'ScreenLink.Service';  Dir = 'windows\ScreenLink.Service';  What = 'Windows 服务（Session 0）' },
    @{ Name = 'ScreenLink.Agent';    Dir = 'windows\ScreenLink.Agent';    What = '采集代理（交互式会话）' },
    @{ Name = 'ScreenLink.Windows';  Dir = 'windows\ScreenLink.Windows';  What = '设置界面 + 托盘' }
)

if ($SkipPublish) {
    if (-not (Test-Path $PublishDir)) {
        Fail "-SkipPublish 指定了复用发布目录，但目录不存在：$PublishDir"
    }
    Write-Step "复用已有发布目录：$PublishDir"
}
else {
    Write-Step "发布到全新目录：$PublishDir"
    if (Test-Path $PublishDir) {
        Remove-Item $PublishDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null

    foreach ($p in $projects) {
        $proj = Join-Path $repoRoot (Join-Path $p.Dir ($p.Name + '.csproj'))
        Write-Host "  发布 $($p.What) ..."

        $publishArgs = @(
            'publish', $proj,
            '-c', $Configuration,
            '-r', $Runtime,
            '--self-contained', 'false',
            '-p:PublishSingleFile=false',
            '-p:DebugType=none',
            '-p:DebugSymbols=false',
            '-o', $PublishDir,
            '-v', 'minimal'
        )
        if ($buildExtra.Count -gt 0) {
            $publishArgs += $buildExtra
        }

        # 杀毒软件、网盘同步客户端、并行构建都可能短暂占住 obj\ 里的中间文件，
        # 失败后重试几次即可。
        $publishAttempts = 3
        for ($attempt = 1; $attempt -le $publishAttempts; $attempt++) {
            & dotnet @publishArgs
            if ($LASTEXITCODE -eq 0) {
                break
            }
            if ($attempt -ge $publishAttempts) {
                Fail "发布 $($p.Name) 失败（退出码 $LASTEXITCODE）。"
            }
            Write-Host "    发布时文件被占用，几秒后重试（第 $attempt/$publishAttempts 次）" -ForegroundColor Yellow
            Start-Sleep -Seconds 5
        }
    }
}

# ===== 2. 复制到收割目录并剔除运行数据 =====
Write-Step "准备安装负载：$payloadDir"
if (Test-Path $payloadDir) {
    Remove-Item $payloadDir -Recurse -Force
}
New-Item -ItemType Directory -Path $payloadDir -Force | Out-Null

try {
    Copy-Item -Path (Join-Path $PublishDir '*') -Destination $payloadDir -Recurse -Force
}
catch {
    Fail "复制发布输出失败：$($_.Exception.Message)"
}

# 2.1 图标（快捷方式 / 托盘备用）
$iconSrc = Join-Path $repoRoot 'windows\ScreenLink.Windows.Core\Assets\screenlink.ico'
if (Test-Path $iconSrc) {
    Copy-Item $iconSrc (Join-Path $payloadDir 'screenlink.ico') -Force
}

# 2.2 adb（USB 模式必需）
#
# ⚠️ 三个文件**一个都不能少**：
#   adb.exe          主程序
#   AdbWinApi.dll    adb 的 USB 层（缺了 → 认不到 USB 设备）
#   AdbWinUsbApi.dll USB 通信层（缺了 → adb 起得来但连不上任何设备）
#   NOTICE.txt       Android SDK 的再分发许可声明 —— 带上 adb 就必须一起带
$adbSrc = if ($PlatformToolsDir) { $PlatformToolsDir }
          elseif ($env:SCREENLINK_PLATFORM_TOOLS) { $env:SCREENLINK_PLATFORM_TOOLS }
          else { Join-Path $repoRoot 'tools\platform-tools' }
if (-not (Test-Path $adbSrc)) {
    # ⚠️ 不只是警告：下面"检查必需文件"会把 adb 三个文件当作必需项，缺了构建直接失败。
    #    这里先把"怎么拿到 adb"说清楚，省得对着一句"缺少 tools\platform-tools\adb.exe"发呆。
    Write-Host ''
    Write-Host "  !! 找不到 adb：$adbSrc" -ForegroundColor Yellow
    Write-Host '     adb 是 USB 模式必需的。三种方式任选其一：' -ForegroundColor Yellow
    Write-Host '       1) 把 platform-tools 的 adb.exe / AdbWinApi.dll / AdbWinUsbApi.dll / NOTICE.txt' -ForegroundColor Yellow
    Write-Host '          放到仓库的 tools\platform-tools\（该目录被 .gitignore 忽略，不会进版本库）' -ForegroundColor Yellow
    Write-Host '       2) 设环境变量 SCREENLINK_PLATFORM_TOOLS 指向已有的 platform-tools 目录' -ForegroundColor Yellow
    Write-Host '       3) 构建时传 -PlatformToolsDir <目录>' -ForegroundColor Yellow
    Write-Host '     下载：https://developer.android.com/tools/releases/platform-tools' -ForegroundColor Yellow
    Write-Host ''
}
$adbDst = Join-Path $payloadDir 'tools\platform-tools'
if (Test-Path $adbSrc) {
    New-Item -ItemType Directory -Path $adbDst -Force | Out-Null
    foreach ($f in @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll', 'NOTICE.txt')) {
        $s = Join-Path $adbSrc $f
        if (Test-Path $s) { Copy-Item $s $adbDst -Force }
        else { Write-Host "    adb 缺少 $f" -ForegroundColor Yellow }
    }
}
else {
    Write-Host '  仓库里没有 tools\platform-tools —— 装好后 USB 模式不可用' -ForegroundColor Yellow
}

# 2.3 虚拟 HID 驱动包（可选组件）
#
# ⚠️ 必须带上 .cat —— 没有它，SetupAPI 把驱动装进 DriverStore 时签名校验过不了。
$hid = Join-Path $repoRoot 'windows\ScreenLink.VirtualHidUmdf\out'
if (Test-Path (Join-Path $hid 'screenlinkhidumdf.inf')) {
    Write-Host '  复制虚拟 HID 驱动包（可选组件）...'
    $hidFiles = @('ScreenLinkHidUmdf.dll', 'screenlinkhidumdf.inf', 'ScreenLinkHidUmdf.cat')
    $hidOptional = @('ScreenLinkHidUmdf.cer')
    $dstVhf = Join-Path $payloadDir 'vhf'
    New-Item -ItemType Directory -Path $dstVhf -Force | Out-Null
    foreach ($n in $hidFiles) {
        $s = Join-Path $hid $n
        if (Test-Path $s) { Copy-Item $s (Join-Path $dstVhf $n) -Force }
        else { Write-Host "    驱动包缺少 $n" -ForegroundColor Yellow }
    }
    foreach ($n in $hidOptional) {
        $s = Join-Path $hid $n
        if (Test-Path $s) { Copy-Item $s (Join-Path $dstVhf $n) -Force }
    }
}
else {
    Write-Host '  虚拟 HID 驱动包还没构建（windows\ScreenLink.VirtualHidUmdf\build-umdf.ps1）' -ForegroundColor Yellow
}

# 2.4 虚拟显示器驱动包（IddCx）
$vdd = Join-Path $repoRoot 'windows\ScreenLink.VirtualDisplay\out'
if (Test-Path $vdd) {
    $vddInf = Get-ChildItem $vdd -Filter '*.inf' -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($vddInf) {
        Write-Host '  复制虚拟显示器驱动包（vdd\）...'
        $dstVdd = Join-Path $payloadDir 'vdd'
        New-Item -ItemType Directory -Path $dstVdd -Force | Out-Null
        foreach ($f in (Get-ChildItem $vdd -File)) {
            Copy-Item $f.FullName (Join-Path $dstVdd $f.Name) -Force
        }
    }
}
else {
    Write-Host '  未找到内置虚拟显示器驱动包（windows\ScreenLink.VirtualDisplay\out）' -ForegroundColor Yellow
}

# 2.5 删除禁止的目录
$removedDirs = New-Object System.Collections.Generic.List[string]
Get-ChildItem $payloadDir -Directory -Recurse -Force | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
    $relative = $_.FullName.Substring($payloadDir.Length + 1)
    if (Test-ForbiddenReleaseDirectory $_.Name) {
        $removedDirs.Add($relative)
        Remove-Item $_.FullName -Recurse -Force
    }
}
if ($removedDirs.Count -gt 0) {
    $removedDirs | ForEach-Object { Write-Host "    剔除目录：$_" -ForegroundColor DarkGray }
}

# 2.6 删除禁止的文件（以及调试符号）
$removedFiles = New-Object System.Collections.Generic.List[string]
Get-ChildItem $payloadDir -File -Recurse -Force | ForEach-Object {
    $relative = $_.FullName.Substring($payloadDir.Length + 1)
    if ($allowedFiles -contains $relative) {
        return
    }
    $isForbidden = ($_.Extension -eq '.pdb') -or (Test-ForbiddenReleaseFile $_.Name)
    if ($isForbidden) {
        $removedFiles.Add($relative)

        # 删不掉多半是网盘同步/杀软正占着这个文件，隔几秒再删即可。
        $removed = $false
        for ($try = 1; $try -le 5; $try++) {
            try {
                Remove-Item $_.FullName -Force -ErrorAction Stop
                $removed = $true
                break
            }
            catch {
                Start-Sleep -Seconds 3
            }
        }

        if (-not $removed) {
            Fail "剔除文件失败（被占用）：$relative"
        }
    }
}
if ($removedFiles.Count -gt 0) {
    $removedFiles | ForEach-Object { Write-Host "    剔除文件：$_" -ForegroundColor DarkGray }
}

# 2.7 删除空的父目录
Get-ChildItem $payloadDir -Directory -Recurse -Force | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
    if (-not (Get-ChildItem $_.FullName -Force)) {
        Remove-Item $_.FullName -Recurse -Force
    }
}

# 2.8 把服务程序挪出负载目录
#
# ⚠️ ScreenLink.Service.exe 必须由 **ServiceInstall 组件自己声明**
#    （服务组件的二进制和 ServiceInstall 必须在同一个组件里，
#    否则 MSI 算不出 ImagePath）。
#    而 <Files Include="$(PayloadDir)\**" /> 这个通配符 harvest
#    **不支持 Exclude**（WiX v6）—— 只要文件在 payload 里就会被装一遍，
#    加上服务组件那一份 = 同一个文件装两遍（MSI 报 1913）。
#
#    所以这里把 exe 物理挪到 payload 外面，源路径用 $(ServiceExePath)
#    单独传给 WiX。
$serviceExeSource = Join-Path $payloadDir 'ScreenLink.Service.exe'
$serviceExeDir = Join-Path $StagingDir 'service'
$serviceExePath = Join-Path $serviceExeDir 'ScreenLink.Service.exe'
if (-not (Test-Path $serviceExeSource -PathType Leaf)) {
    Fail "负载里找不到 ScreenLink.Service.exe（发布是不是没跑全？）"
}
if (Test-Path $serviceExeDir) {
    Remove-Item $serviceExeDir -Recurse -Force
}
New-Item -ItemType Directory -Path $serviceExeDir -Force | Out-Null
Move-Item $serviceExeSource $serviceExePath -Force
Write-Host '    ScreenLink.Service.exe 已移出负载目录（由服务组件单独声明）' -ForegroundColor DarkGray
$serviceExePathForWix = $serviceExePath.Replace('\', '/')

# ===== 3. 必需文件检查 =====
Write-Step '检查必需文件'
# 服务程序已经被挪到负载目录外面了（见 2.8），单独检查它的落点。
$missing = New-Object System.Collections.Generic.List[string]
foreach ($item in (Get-ReleasePayloadMissingItems $payloadDir)) {
    if ($item -ne 'ScreenLink.Service.exe') {
        $missing.Add($item)
    }
}
if (-not (Test-Path $serviceExePath -PathType Leaf)) {
    $missing.Add('ScreenLink.Service.exe')
}
if ($missing.Count -gt 0) {
    $missing | ForEach-Object { Write-Host "    缺少 $_" -ForegroundColor Red }
    Fail '发布输出缺少必需文件（目标机器上装完不可用）。'
}
Write-Host '    必需文件齐全' -ForegroundColor Green

# 3.1 运行数据复查（收割前最后一道闸）
$leftovers = Get-ReleasePayloadProblems $payloadDir
if ($leftovers.Count -gt 0) {
    $leftovers | Select-Object -First 30 | ForEach-Object { Write-Host "    $_" -ForegroundColor Red }
    Fail '安装负载里仍有运行数据，已中止。'
}
Write-Host '    安装负载不含任何运行数据' -ForegroundColor Green

# ===== 4. 编译 MSI =====
#
# 每种语言各出一个安装包。
#
# 安装向导的文案写在 Strings.*.wxl 里（单一来源），
# 构建前先用 tools\apply_strings.py 把文案替换进 .wxs。
#
# 为什么不用 WiX 的 [!StringId] 机制：那套写法在 WiX v6 上解析出来是**空串**
# （控件文字、窗口标题全部变空），安装向导直接没有标题。
$wix = Resolve-WixCommand
Write-Host "  WiX：$wix"

New-Item -ItemType Directory -Path $outputRootFull -Force | Out-Null

# 路径转斜杠 / 指向预处理变量，避免被当成 glob 展开
$payloadDirForWix = $payloadDir.Replace('\', '/')
$iconFile = Join-Path $repoRoot 'windows\ScreenLink.Windows.Core\Assets\screenlink.ico'
if (-not (Test-Path $iconFile)) {
    Fail "找不到应用图标：$iconFile"
}
$iconFileForWix = $iconFile.Replace('\', '/')

# 品牌位图与双语 RTF 许可协议（缺失时自动由脚本生成）
$assetsDir = Join-Path $installerDir 'assets'
$requiredAssets = @(
    'wizard-hero.bmp',
    'wizard-banner.bmp',
    'wizard-card-hero.bmp',
    'wizard-card-interior.bmp'
)
$missingArtwork = $requiredAssets | Where-Object { -not (Test-Path (Join-Path $assetsDir $_)) }
if ($missingArtwork) {
    Write-Step '生成安装包品牌位图资源'
    & python (Join-Path $installerDir 'tools\generate-artwork.py')
    if ($LASTEXITCODE -ne 0) {
        Fail "生成安装包品牌位图失败（退出码 $LASTEXITCODE）"
    }
}
$missingLicenses = @('License.en-US.rtf', 'License.zh-CN.rtf') | Where-Object { -not (Test-Path (Join-Path $assetsDir $_)) }
if ($missingLicenses) {
    Write-Step '生成双语许可协议 RTF'
    & python (Join-Path $installerDir 'tools\generate-licenses.py')
    if ($LASTEXITCODE -ne 0) {
        Fail "生成许可协议 RTF 失败（退出码 $LASTEXITCODE）"
    }
}
$assetsDirForWix = $assetsDir.Replace('\', '/')

# ProductCode 必须固定：按版本号推出来。
#
# ⚠️ 随机 GUID 的话，同一个版本重新构建出来的安装包 ProductCode 会变，
# MajorUpgrade 会把「上一个自己」当成旧版本卸载——而那个旧版本可能装在
# 另一个位置（每用户 / 全机器），卸载失败，安装就以 1715 收场
# （"无法安装此升级程序"）。
$md5 = [System.Security.Cryptography.MD5]::Create()
$hash = $md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes("ScreenLink|$version"))
$productCode = '{' + ([guid]::new($hash)).ToString().ToUpper() + '}'
Write-Host "  ProductCode: $productCode"

# ⚠️ **PackageCode 钉不住**（WiX v6）：
#   - `Package/@PackageCode` 这个属性不存在；
#   - `Package/@Id` 只收标识符（不能是 GUID）；
#   - `-d PackageCode=...` 预处理变量会被忽略。
#   → WiX 每次构建都生成一个**随机**的 PackageCode。
#
#   后果：**重新构建过的同版本包**装不上（msiexec 报 1638
#   「已安装了此产品的其它版本」—— Windows Installer 按 PackageCode 认包）。
#   真实用户不受影响（下载同一个文件 = 同一个 PackageCode）；
#   开发时重装请先卸载，或者直接用 tools\deploy-msi.ps1（它会自动先卸载）。

# 语言列表：文件名 = LCID（安装包名里带语言后缀）
$languages = @(
    @{ Name = 'en-US'; Lcid = 1033; Suffix = '' },
    @{ Name = 'zh-CN'; Lcid = 2052; Suffix = '-zh-CN' }
)

$wxsTemplate = Join-Path $installerDir 'ScreenLink.Installer.wxs'

foreach ($language in $languages) {
    $stringsFile = Join-Path $installerDir ("Strings.{0}.wxl" -f $language.Name)
    if (-not (Test-Path $stringsFile)) {
        Fail "缺少语言文件：$stringsFile"
    }

    $target = Join-Path $outputRootFull ("ScreenLink-{0}-{1}{2}.msi" -f $version, $Runtime, $language.Suffix)
    if (Test-Path $target) {
        # 上一轮的安装进程可能还占着这个文件，删不掉就重试几次。
        for ($attempt = 1; $attempt -le 10; $attempt++) {
            try {
                Remove-Item $target -Force -ErrorAction Stop
                break
            }
            catch {
                if ($attempt -ge 10) { throw }
                Start-Sleep -Seconds 2
            }
        }
    }

    # 用该语言的文案生成一份 .wxs
    $generated = Join-Path $StagingDir ("ScreenLink.Installer.{0}.wxs" -f $language.Name)
    & python (Join-Path $installerDir 'tools\apply_strings.py') $wxsTemplate $stringsFile $generated
    if ($LASTEXITCODE -ne 0) {
        Fail "生成 $($language.Name) 的 .wxs 失败（退出码 $LASTEXITCODE）"
    }

    $licenseRtf = Join-Path $assetsDir ("License.{0}.rtf" -f $language.Name)
    if (-not (Test-Path $licenseRtf)) {
        Fail "缺少许可协议 RTF：$licenseRtf"
    }
    $licenseRtfForWix = $licenseRtf.Replace('\', '/')

    Write-Step "编译 MSI（$($language.Name)）"
    Write-Host "  WiX：$wix"

    $wixArgs = @(
        'build',
        '-arch', 'x64',
        '-d', "ProductVersion=$version",
        '-d', "PayloadDir=$payloadDirForWix",
        '-d', "ServiceExePath=$serviceExePathForWix",
        '-d', "IconFile=$iconFileForWix",
        '-d', "AssetsDir=$assetsDirForWix",
        '-d', "LicenseRtf=$licenseRtfForWix",
        '-d', "PackageLanguage=$($language.Lcid)",
        '-d', "ProductCode=$productCode",
        '-o', $target,
        $generated
    )
    & $wix @wixArgs
    if ($LASTEXITCODE -ne 0) {
        Fail "WiX 编译失败（退出码 $LASTEXITCODE）"
    }
    if (-not (Test-Path $target)) {
        Fail "WiX 没有生成 MSI：$target"
    }

    $msiInfo = Get-Item $target
    Write-Host ''
    Write-Host "MSI 生成成功：$target" -ForegroundColor Green
    Write-Host ("  大小：{0:N2} MB" -f ($msiInfo.Length / 1MB))

    if ($language.Suffix -eq '') {
        $msiPath = $target
    }
}

# ===== 4.5 可选：代码签名 =====
#
# 没有签名的 MSI / exe：SmartScreen 会拦（"Windows 已保护你的电脑"），
# 虚拟 HID / 虚拟显示器驱动更是装不上（驱动分发要 attestation 签名）。
# 所以给一条顺手的路：有证书就签，没有就明说"未签名"，别让人以为已经签了。
$signedTargets = @()
if ($Sign) {
    $signtool = $null
    $onPath = Get-Command 'signtool.exe' -ErrorAction SilentlyContinue
    if ($onPath) { $signtool = $onPath.Source }
    else {
        $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
        $cand = Get-ChildItem $kits -Recurse -Filter 'signtool.exe' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($cand) { $signtool = $cand.FullName }
    }
    if (-not $signtool) { Fail '找不到 signtool.exe（装 Windows SDK，或去掉 -Sign）。' }

    $common = @('sign', '/fd', 'SHA256', '/td', 'SHA256', '/tr', $TimestampUrl)
    if ($CertThumbprint) { $cred = @('/s', 'My', '/sha1', $CertThumbprint) }
    elseif ($PfxPath) { $cred = @('/f', $PfxPath); if ($PfxPassword) { $cred += @('/p', $PfxPassword) } }
    else { Fail '-Sign 需要 -PfxPath 或 -CertThumbprint 之一。' }

    Write-Step '代码签名（Authenticode）'
    foreach ($msi in Get-ChildItem $outputRootFull -Filter 'ScreenLink-*.msi' -File) {
        & $signtool @common @cred $msi.FullName | ForEach-Object { Write-Host "  $_" }
        if ($LASTEXITCODE -ne 0) { Fail "签名失败：$($msi.Name)（signtool 退出码 $LASTEXITCODE）" }
        $signedTargets += $msi.FullName
        Write-Host "  已签名：$($msi.Name)" -ForegroundColor Green
    }
}
else {
    Write-Host ''
    Write-Host '  （未签名）要签的话：-Sign -PfxPath <证书.pfx> -PfxPassword <密码>  或  -Sign -CertThumbprint <指纹>' -ForegroundColor DarkGray
}

# ===== 5. 验证：管理安装解包并核对文件清单 =====
if (-not $SkipInstallTest) {
    Write-Step '验证：msiexec /a 管理安装'
    $extractDir = Join-Path $StagingDir 'verify'
    if (Test-Path $extractDir) {
        Remove-Item $extractDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $extractDir -Force | Out-Null

    $logFile = Join-Path $StagingDir 'msiexec-admin.log'

    # 1618 = "另一个安装正在进行中"。
    #
    # 上一轮安装被中断（例如用户在提权弹窗上点了取消）时，Windows Installer
    # 服务会把互斥体按住不放，之后所有 msiexec 调用都返回 1618。
    # 这不是这个安装包的问题，所以把它当成「验证跳过」而不是「构建失败」。
    $exitCode = 1618
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        $process = Start-Process -FilePath 'msiexec.exe' `
            -ArgumentList @('/a', "`"$msiPath`"", '/qn', "TARGETDIR=`"$extractDir`"", '/l*v', "`"$logFile`"") `
            -Wait -PassThru
        $exitCode = $process.ExitCode

        if ($exitCode -ne 1618) {
            break
        }

        Write-Host "  Windows Installer 正忙（1618），重试 $attempt/3 …" -ForegroundColor Yellow
        Start-Sleep -Seconds 10
    }

    if ($exitCode -eq 1618) {
        Write-Host '  跳过解包验证：Windows Installer 被上一次中断的安装占用（1618）。' -ForegroundColor Yellow
        Write-Host '  安装包本身已编译并通过内容检查；重启后再跑一次即可补上这项验证。' -ForegroundColor Yellow
    }
    else {
        if ($exitCode -ne 0) {
            if (Test-Path $logFile) {
                Get-Content $logFile -Tail 40 | ForEach-Object { Write-Host "  $_" -ForegroundColor DarkGray }
            }
            Fail "管理安装失败（msiexec 退出码 $exitCode）。"
        }

        $extracted = Get-ChildItem $extractDir -File -Recurse -Force
        $extractedDirs = Get-ChildItem $extractDir -Directory -Recurse -Force
        $normalized = $extracted | ForEach-Object {
            $_.FullName.Substring($extractDir.Length + 1).Replace('\', '/')
        }

        $problems = New-Object System.Collections.Generic.List[string]
        foreach ($item in $requiredItems) {
            $needle = $item.Replace('\', '/')
            $hit = $normalized | Where-Object { $_ -eq $needle -or $_ -like "*/$needle" -or $_ -like "*/$needle/*" }
            if (-not $hit) {
                $problems.Add("缺少 $item")
            }
        }

        # 运行数据复查：目录名
        foreach ($dir in $extractedDirs) {
            $relative = $dir.FullName.Substring($extractDir.Length + 1)
            if (Test-ForbiddenReleaseDirectory $dir.Name) {
                $problems.Add("运行数据目录 $relative")
            }
        }

        # 运行数据复查：文件名
        foreach ($file in $extracted) {
            $relative = $file.FullName.Substring($extractDir.Length + 1)
            if ($allowedFiles -contains $relative) {
                continue
            }
            if (Test-ForbiddenReleaseFile $file.Name) {
                $problems.Add("运行数据文件 $relative")
            }
        }

        if ($problems.Count -gt 0) {
            $problems | Select-Object -First 30 | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
            Fail '管理安装解包结果与预期不符。'
        }

        Write-Host ("  解包文件数：{0}" -f $extracted.Count) -ForegroundColor Green
        Write-Host '  解包内容包含全部必需文件，且不含运行数据' -ForegroundColor Green
    }
}

# ===== 6. 生成 .sha256 校验文件 =====
Write-Step '生成 SHA256 校验文件'
foreach ($msi in Get-ChildItem $outputRootFull -Filter '*.msi' -File -ErrorAction SilentlyContinue) {
    $hash = (Get-FileHash $msi.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $sidecar = "$($msi.FullName).sha256"
    [System.IO.File]::WriteAllText($sidecar, "$hash  $($msi.Name)`n", (New-Object System.Text.UTF8Encoding($false)))
    Write-Host ("  {0}  {1}" -f $hash.Substring(0, 16), $msi.Name)
}

Write-Host ''
Write-Host '完成。' -ForegroundColor Green
Write-Host "  MSI：$msiPath"
