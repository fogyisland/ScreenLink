# build-umdf.ps1 —— 用 MSVC + WDK 编译 ScreenLink 的 UMDF 2.0 HID miniport 虚拟键盘
#
# 与 build-msvc.ps1（内核态 KMDF）的区别：
#   * 输出是 **DLL**（UMDF2 驱动是用户态 DLL），入口 DllMain
#   * 链接 WdfDriverStubUm.lib（WdfFunctions_020XX / WdfDriverGlobals），
#     **不需要** VhfUm.lib —— 这条路是 MsHidUmdf 的 HID miniport，
#     不再经过 vhf.sys
#   * 不需要 devcon 建 root 设备以外的任何东西；root 设备由 devcon install 创建
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File build-umdf.ps1
#   powershell -ExecutionPolicy Bypass -File build-umdf.ps1 -NoSign
param(
    [switch] $NoSign,
    [string] $OutDir = "out",
    # UMDF 版本。**必须**和 INF 里的 UmdfLibraryVersion 一致。
    #
    # ⚠️ 为什么不能取"最大可用版本"（原来是那样写的）：
    #    WDK 装在机器上不等于**运行时的 INF schema** 支持到那一版。
    #    这台机器（Win11 26100/26300）WDK 有 2.35 的头文件和导入库，
    #    但 setupapi 明确报 "Using WDF schema version 2.23 when section
    #    requires version 2.35" —— 系统的 UMDF INF 解析器只认到 2.23。
    #    结果：INF 声明 2.35 → 注册表里 WdfMinorVersion 跟 DLL 想要的
    #    WdfFunctions_02035 对不上 → 函数表槽位错位 → WUDFHost 加载后
    #    立刻 0xC0000005（崩溃点正是一条 call [r9+rax]）。
    #
    #    本机能正常工作的 inbox UMDF 驱动里，最高只到 2.25（hidcfu），
    #    连 USB xHCI 都只写 2.23。所以默认钉在 2.23。
    [string] $UmdfVersion = "2.23"
)

# ⚠️ 不能用 Stop：cl/link 的警告走 stderr，被合并成错误记录后会把脚本打断。
#    改成 Continue，靠 $LASTEXITCODE 判断成败。
$ErrorActionPreference = "Continue"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$Root      = Split-Path -Parent $MyInvocation.MyCommand.Path
$Out       = Join-Path $Root $OutDir
$KitsRoot  = "C:\Program Files (x86)\Windows Kits\10"
$SdkVer    = (Get-ChildItem "$KitsRoot\Include" -Directory | Where-Object { $_.Name -match '^10\.0\.\d+' } |
              Sort-Object Name -Descending | Select-Object -First 1).Name
# UMDF 版本由参数决定（默认 2.23，见 param 里的说明），不再自动取最大值。
$UmdfVer   = $UmdfVersion

Write-Host "== 环境 =="
Write-Host "  SDK     : $SdkVer"
Write-Host "  UMDF    : $UmdfVer"

if (-not $SdkVer) { throw "找不到 Windows SDK（$KitsRoot\Include\10.0.*）" }
if (-not (Test-Path "$KitsRoot\Include\wdf\umdf\$UmdfVer")) {
    throw "找不到 UMDF 头文件（$KitsRoot\Include\wdf\umdf\$UmdfVer）。可选：$((Get-ChildItem "$KitsRoot\Include\wdf\umdf" -Directory | Select-Object -ExpandProperty Name) -join ', ')"
}

# ---------- MSVC ----------
function Find-VcVars {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $paths = & $vswhere -latest -products * `
            -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
            -property installationPath
        foreach ($p in $paths) {
            $vc = Join-Path $p "VC\Auxiliary\Build\vcvars64.bat"
            if (Test-Path $vc) { return $vc }
        }
    }
    foreach ($r in @("C:\Program Files\Microsoft Visual Studio", "C:\Program Files (x86)\Microsoft Visual Studio", "C:\BuildTools")) {
        if (-not (Test-Path $r)) { continue }
        $found = Get-ChildItem $r -Recurse -Depth 5 -Filter "vcvars64.bat" -ErrorAction SilentlyContinue |
                 Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    return $null
}

function Import-VcEnv([string] $VcVars) {
    $lines = & cmd.exe /c "`"$VcVars`" >nul 2>&1 && set"
    foreach ($line in $lines) {
        if ($line -match '^([^=]+)=(.*)$') {
            Set-Item -Path "Env:$($matches[1])" -Value $matches[2]
        }
    }
}

$vcvars = Find-VcVars
if (-not $vcvars) { throw "找不到 MSVC（需要 cl.exe / link.exe）" }
Import-VcEnv -VcVars $vcvars
Write-Host "  MSVC    : $((Get-Command cl.exe -ErrorAction SilentlyContinue).Source)"

# ---------- 头文件 / 库 ----------
$incKm    = Join-Path $KitsRoot "Include\$SdkVer\km"
$incShared= Join-Path $KitsRoot "Include\$SdkVer\shared"
$incUmdf  = Join-Path $KitsRoot "Include\wdf\umdf\$UmdfVer"
# UMDF2 的 WDF 全局符号（WdfFunctions_020XX / WdfDriverGlobals）在这个库里
$libWdfStub = Join-Path $KitsRoot "Lib\wdf\umdf\x64\$UmdfVer\WdfDriverStubUm.lib"
# hidport.h 需要的 HID 常量（IOCTL_HID_* / HID_XFER_PACKET）都在 km 目录
$incHidPort = Join-Path $incKm "hidport.h"

foreach ($p in @($incKm, $incShared, $incUmdf, $libWdfStub, $incHidPort)) {
    if (-not (Test-Path $p)) { throw "缺少: $p" }
}
Write-Host "  hidport : $incHidPort"
Write-Host "  UMDF 库 : $libWdfStub"

New-Item -ItemType Directory -Force -Path $Out | Out-Null

# ---------- 编译 ----------
$src = Join-Path $Root "ScreenLinkHidUmdf.c"
$obj = Join-Path $Out  "ScreenLinkHidUmdf.obj"
$dll = Join-Path $Out  "ScreenLinkHidUmdf.dll"

$defines = @(
    "/D_WIN64", "/D_AMD64_", "/DNTDDI_VERSION=0x0A000008",
    "/DUMDF_VERSION_MAJOR=$($UmdfVer.Split('.')[0])", "/DUMDF_VERSION_MINOR=$($UmdfVer.Split('.')[1])",
    "/D_WIN32_WINNT=0x0A000008"
)

Write-Host "== 编译 =="
& cl.exe /nologo /c /W4 /WX- /GS- /Od /Zl /EHsc- /utf-8 @defines `
    "/I$incKm" "/I$incShared" "/I$incUmdf" "/Fo$obj" $src 2>&1 |
    ForEach-Object { "  $_" }
if ($LASTEXITCODE -ne 0) { throw "编译失败（exit=$LASTEXITCODE）" }

Write-Host "== 链接 =="
# UMDF2 驱动是**普通的用户态 DLL**（不是内核镜像）。
#
# ⚠️⚠️ 入口点必须是 **DllMain**，不是 FxDriverEntryUm！⚠️⚠️
#
#   这是设备装好后一直 Code 31（CM_PROB_FAILED_ADD）的**真正原因**。
#
#   之前写的 /SUBSYSTEM:NATIVE /ENTRY:FxDriverEntryUm 把桩函数当成了 PE 入口点：
#   加载器按 DllMain 的约定调用它 —— (hInstance, DLL_PROCESS_ATTACH, 0)，
#   **加载器接口根本没传进来** → 桩里
#       FxDriverEntryUmWorker(LoaderInterface=0x1, ...)
#   立刻失败，WdfFunctions / WdfDriverGlobals 两张表都是 NULL →
#   我们的 DriverEntry 压根没被调用过（所以 VhfLog 一行都没写），
#   而设备报 Code 31。WER 里的崩溃偏移 0x2600 就是 `jmp rax` 那条指令。
#
#   正确形状（和 inbox 的 HidCfu.dll / EhStorPwdDrv.dll 完全一致）：
#     * subsystem  = WINDOWS (GUI)
#     * entry point = DllMain
#     * 导出表      = FxDriverEntryUm（供 WUDFHost 用 GetProcAddress 取）
#   WUDFHost 加载 DLL 后自己 GetProcAddress("FxDriverEntryUm") 并调它，
#   桩负责绑 WdfFunctions_020XX / WdfDriverGlobals，然后回调 DriverEntry。
#
# 其它两个坑：
#   1) CRT 的启动代码（DllMainCRTStartup）没链进来的话会 LNK2001，
#      所以直接用 /ENTRY:DllMain（我们自己的、什么都不做的那个）；
#   2) DbgPrintEx（DbgPrint 底层）在 ntdll 里，要显式链；
#   3) /O2 会把 SL_Zero/SL_Copy 的循环识别成 memset/memcpy —— 链接时链 ucrt.lib
#      （memcpy/memset 现在住在 ucrtbase.dll 里，msvcrt.lib 只是转发壳）。
# 用 cl 来链（自动带上 CRT 搜索路径），链接器选项用 /link 传。
$libUcrt = Join-Path $KitsRoot "Lib\$SdkVer\ucrt\x64\ucrt.lib"
if (-not (Test-Path $libUcrt)) { throw "缺少: $libUcrt" }
Write-Host "  ucrt 库 : $libUcrt"

& cl.exe /nologo /LD $obj $libWdfStub `
    /link "/OUT:$dll" /SUBSYSTEM:WINDOWS /ENTRY:DllMain /MACHINE:X64 /OPT:REF /OPT:ICF `
          ntdll.lib kernel32.lib $libUcrt 2>&1 | ForEach-Object { "  $_" }
if ($LASTEXITCODE -ne 0) { throw "链接失败（exit=$LASTEXITCODE）" }
if (-not (Test-Path $dll)) { throw "链接器没有产出 $dll（注意：/OUT: 必须放在 /link 后面，cl 自己会吞掉 /OUT）" }

Write-Host ("  产物: {0}  {1} 字节" -f $dll, (Get-Item $dll).Length)

# ---------- 把 INF 同步到 out 并修 UmdfLibraryVersion ----------
#
# ⚠️ 这一步以前只改了 $Root 下的 INF，**没有拷进 out** ——
#    于是 out 里永远留着上一次手工放的旧 INF，devcon install 用的就是它。
#    症状：改完 INF 重新装，setupapi.dev.log 里还是老内容
#    （比如 "Included INFs = hidvhf.inf" 只有一个、UpperFilters 永远是空），
#    让人误以为 INF 语法不对，其实根本没被读。
$infSrc = Join-Path $Root "screenlinkhidumdf.inf"
$infOut = Join-Path $Out  "screenlinkhidumdf.inf"
if (-not (Test-Path $infSrc)) { throw "缺少: $infSrc" }
$infText = [System.IO.File]::ReadAllText($infSrc, [System.Text.Encoding]::UTF8)
$umdfFull = if ($UmdfVer -match '^\d+\.\d+$') { "$UmdfVer.0" } else { $UmdfVer }
$newText = [regex]::Replace(
    $infText,
    '(?m)^(\s*UmdfLibraryVersion\s*=\s*)[\d\.]+',
    { param($m) $m.Groups[1].Value + $umdfFull }
)

# ---------- 递增 DriverVer ----------
#
# ⚠️ 为什么每次构建都要递增：SetupAPI 只在**新 DriverVer 严格大于**已安装的版本时
#    才替换 DriverStore 里的文件。版本号不动的后果是 `devcon update` 输出
#    "Drivers installed successfully" 但**加载的还是旧 DLL** ——
#    症状极难查：改完报告描述符重新装，FeatureReportByteLength 还是 0，
#    GET_DEVICE_DESCRIPTOR 返回的 wReportLength 还是旧值。
#
# 版本号格式：1.0.<build>.<rev>，build = 自 2026-01-01 起的天数，
# rev = 当天的秒数/2（同一秒内连跑两次也不撞）。这样天然单调递增，
# 不需要维护计数器文件，也不怕仓库里那份 INF 被手改回老版本。
$nowUtc  = [DateTime]::UtcNow
$buildNo = [int]($nowUtc.Date - [DateTime]::new(2026, 1, 1)).TotalDays
$revNo   = [int]($nowUtc.TimeOfDay.TotalSeconds / 2)
$verText = "1.0.{0}.{1}" -f $buildNo, $revNo
$dateText = $nowUtc.ToString("MM/dd/yyyy")
$newText = [regex]::Replace(
    $newText,
    '(?m)^(\s*DriverVer\s*=\s*)[^,\r\n]*,\s*[\d\.]+',
    { param($m) $m.Groups[1].Value + $dateText + "," + $verText }
)

[System.IO.File]::WriteAllText($infSrc, $newText, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText($infOut, $newText, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "  INF     : $infOut (UmdfLibraryVersion = $umdfFull, DriverVer = $dateText,$verText)"

# ---------- 签名 + 生成 catalog ----------
#
# ⚠️ 本机的 makecat.exe / inf2cat.exe **都是坏的**：
#    * makecat.exe（x64 版）报 member file 不存在，x86 版报 "Succeeded" 但产出 0 字节的 .cat
#    * inf2cat.exe 任何参数都报 "Parameter format not correct"
#    → 改用 `New-FileCatalog -CatalogVersion 2`（Win7+ 起系统自带，生成的 cat 能被
#      signtool 签、能被 SetupAPI 校验）。目录里只放 dll + inf，
#      多放别的文件会让 cat 变大且毫无意义。
#
# ⚠️ INF 文件名在 catalog 里必须能被驱动库找到：Windows 把 INF 发布到
#    DriverStore 时会存成**全小写**，而 New-FileCatalog 记录的成员名是
#    文件系统上的原样大小写。所以 INF 本身就叫全小写
#    （screenlinkhidumdf.inf），别用驼峰。
$pfx = Join-Path $Root "ScreenLinkHidUmdf.pfx"
$cer = Join-Path $Root "ScreenLinkHidUmdf.cer"
$signtool = Get-ChildItem "$KitsRoot\bin" -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match "x64" } | Select-Object -First 1

if (-not $NoSign -and -not (Test-Path $pfx)) {
    # 没有签名证书时，优先调用 MfTest.exe cert 生成两级测试证书（根 CA + 代码签名叶子，PFX 含完整链 + 导出 .cer）
    $repoRoot = Split-Path -Parent (Split-Path -Parent $Root)
    $mfTest = Join-Path $repoRoot "windows\MfTest\bin\Release\net8.0-windows\win-x64\MfTest.exe"
    if (Test-Path $mfTest) {
        Write-Host "== 自动生成两级测试签名证书 =="
        & $mfTest cert "CN=ScreenLink Virtual HID Root" "CN=ScreenLink Virtual HID Test" $pfx $cer "screenlink" 2>&1 |
            ForEach-Object { "  $_" }
    }
}

if ($NoSign) {
    Write-Host "== 跳过签名（-NoSign）=="
} elseif (-not (Test-Path $pfx)) {
    Write-Warning "找不到签名证书（$pfx），请先运行 MfTest.exe cert 生成两级证书（或安装时由产品代码自动重签）"
} else {
    Write-Host "== 签名 =="
    if ($signtool) {
        & $signtool.FullName sign /fd sha256 /f $pfx /p screenlink /a $dll 2>&1 |
            ForEach-Object { "  $_" }
        if ($LASTEXITCODE -ne 0) { throw "签名 DLL 失败" }
    } else {
        $certObj = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($pfx, "screenlink")
        $sig1 = Set-AuthenticodeSignature -FilePath $dll -Certificate $certObj -HashAlgorithm SHA256 -IncludeChain All
        if ($sig1.Status -eq 'HashMismatch' -or -not $sig1.SignerCertificate) { throw "签名 DLL 失败: $($sig1.StatusMessage)" }
    }

    $cat = Join-Path $Out "ScreenLinkHidUmdf.cat"
    # New-FileCatalog 会把**目录里所有文件**都收进 cat（含 .obj/.lib/.exp），
    # 所以先只留下 dll + inf，做完 cat 再把 .cer 放进去（不进 catalog，供目标机导入受信任根）。
    $stale = Get-ChildItem $Out -File | Where-Object { $_.Name -notin @("ScreenLinkHidUmdf.dll", "screenlinkhidumdf.inf") }
    foreach ($s in $stale) { Remove-Item $s.FullName -Force }

    New-FileCatalog -Path $Out -CatalogFilePath $cat -CatalogVersion 2 | Out-Null
    if ($signtool) {
        & $signtool.FullName sign /fd sha256 /f $pfx /p screenlink /a $cat 2>&1 |
            ForEach-Object { "  $_" }
        if ($LASTEXITCODE -ne 0) { throw "签名 catalog 失败" }
    } else {
        $certObj = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($pfx, "screenlink")
        $sig2 = Set-AuthenticodeSignature -FilePath $cat -Certificate $certObj -HashAlgorithm SHA256 -IncludeChain All
        if ($sig2.Status -eq 'HashMismatch' -or -not $sig2.SignerCertificate) { throw "签名 catalog 失败: $($sig2.StatusMessage)" }
    }

    if (Test-Path $cer) {
        Copy-Item $cer (Join-Path $Out "ScreenLinkHidUmdf.cer") -Force
        Write-Host "  cer     : $(Join-Path $Out 'ScreenLinkHidUmdf.cer')"
    }
    Write-Host "  cat     : $cat（$((Get-Item $cat).Length) 字节）"
}

Write-Host "== 完成 =="
Write-Host "下一步（推荐：用程序自己的安装入口，不再需要 devcon）:"
Write-Host "  1) 装（管理员）："
Write-Host "     MfTest.exe hiddrv install"
Write-Host "     （或直接在界面「输入注入」卡片点「安装驱动」）"
Write-Host "  2) 查状态："
Write-Host "     MfTest.exe hiddrv status"
Write-Host "  3) 端到端（按键真的进系统了吗）："
Write-Host "     MfTest.exe hidkey"
Write-Host ""
Write-Host "  卸载：MfTest.exe hiddrv remove"
