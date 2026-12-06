# build-umdf.ps1 —— 用 MSVC + WDK 编译 ScreenLink 的 UMDF 2.0 + VHF 虚拟 HID 键盘
#
# 与 build-msvc.ps1（内核态 KMDF）的区别：
#   * 输出是 **DLL**（UMDF2 驱动是用户态 DLL），/SUBSYSTEM:NATIVE，入口 DriverEntry
#   * 链接 VhfUm.lib（VHF 用户态库），**不需要** WDF 导入库
#     （UMDF2 的 WdfDriverCreate 是走 WdfFunctions 表的 inline 函数）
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
$libVhf   = Join-Path $KitsRoot "Lib\$SdkVer\um\x64\VhfUm.lib"
# UMDF2 的 WDF 全局符号（WdfFunctions_020XX / WdfDriverGlobals）在这个库里
$libWdfStub = Join-Path $KitsRoot "Lib\wdf\umdf\x64\$UmdfVer\WdfDriverStubUm.lib"

foreach ($p in @($incKm, $incShared, $incUmdf, $libVhf, $libWdfStub)) {
    if (-not (Test-Path $p)) { throw "缺少: $p" }
}
Write-Host "  VHF 库  : $libVhf"
Write-Host "  UMDF 库 : $libWdfStub"

New-Item -ItemType Directory -Force -Path $Out | Out-Null

# ---------- 编译 ----------
$src = Join-Path $Root "ScreenLinkVhfUmdf.c"
$obj = Join-Path $Out  "ScreenLinkVhfUmdf.obj"
$dll = Join-Path $Out  "ScreenLinkVhfUmdf.dll"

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
# UMDF2：/DLL /SUBSYSTEM:NATIVE
#
# ⚠️⚠️ 入口点必须是 **FxDriverEntryUm**，不是 DriverEntry！⚠️⚠️
#
#   这是整个驱动崩溃（0xC0000005 @ call [r9+rax]）的**真正原因**，不是 WDF 版本问题。
#
#   之前写 /ENTRY:DriverEntry 的时候，PE 头的入口点就是我们的 DriverEntry —— 
#   而 DLL 的入口点会被**加载器直接调用**（DllMain 的位置），
#   参数是 (hInstance, DLL_PROCESS_ATTACH, 0)，碰巧跟我们签名
#   (PDRIVER_OBJECT, PUNICODE_STRING) 的寄存器个数一样，所以"能进去"，
#   但 WdfFunctions 函数表**根本没被绑定**（绑定是 FxDriverEntryUm 干的活），
#   于是 DriverEntry 里第一个 WdfWaitLockCreate 就调到 NULL → 崩。
#
#   正确链路：加载器 → FxDriverEntryUm（stub 提供，负责绑 WdfFunctions_020XX
#   和 WdfDriverGlobals）→ 回调我们的 DriverEntry。
#   内核态 KMDF 用的是 /entry:FxDriverEntry，UMDF 对应的是 **FxDriverEntryUm**。
#   验证方法：dumpbin /exports 看有没有 FxDriverEntryUm，再 dumpbin /headers
#   看 entry point 是不是等于它的 RVA。
#
#   另外三个坑：
#   1) 入口点改成 FxDriverEntryUm 后，CRT 的启动代码不会被拉进来，
#      所以 memcpy / memset / __security_cookie / __GSHandlerCheck 得**显式**链上；
#   2) DbgPrintEx（DbgPrint 底层）在 ntdll 里，也要显式链；
#   3) /O2 会把 SL_Zero 里的清零循环识别成 memset —— 所以要链 ucrt.lib
#      （memcpy/memset 现在住在 ucrtbase.dll 里，msvcrt.lib 只是转发壳）。
# 用 cl 来链（自动带上 CRT 搜索路径），链接器选项用 /link 传。
$libUcrt = Join-Path $KitsRoot "Lib\$SdkVer\ucrt\x64\ucrt.lib"
if (-not (Test-Path $libUcrt)) { throw "缺少: $libUcrt" }
Write-Host "  ucrt 库 : $libUcrt"

& cl.exe /nologo /LD /MD $obj $libWdfStub $libVhf `
    /link "/OUT:$dll" /SUBSYSTEM:NATIVE /ENTRY:FxDriverEntryUm /MACHINE:X64 /OPT:REF /OPT:ICF `
          ntdll.lib kernel32.lib 2>&1 | ForEach-Object { "  $_" }
if ($LASTEXITCODE -ne 0) { throw "链接失败（exit=$LASTEXITCODE）" }
if (-not (Test-Path $dll)) { throw "链接器没有产出 $dll（注意：/OUT: 必须放在 /link 后面，cl 自己会吞掉 /OUT）" }

Write-Host ("  产物: {0}  {1} 字节" -f $dll, (Get-Item $dll).Length)

# ---------- 把 INF 的 UmdfLibraryVersion 同步成同一个版本 ----------
#
# INF 里的 UmdfLibraryVersion 是**驱动包声明**，编译期的头文件版本是**代码实现**，
# 两者不一致时 WUDFHost 会在绑函数表时崩（见 param 里的长注释）。
# 所以不让它们各写各的：编译完就把 INF 改成同一个值，杜绝漂移。
$infSrc = Join-Path $Root "screenlinkvhfumdf.inf"
if (Test-Path $infSrc) {
    $infText = [System.IO.File]::ReadAllText($infSrc, [System.Text.Encoding]::UTF8)
    $umdfFull = if ($UmdfVer -match '^\d+\.\d+$') { "$UmdfVer.0" } else { $UmdfVer }
    $newText = [regex]::Replace(
        $infText,
        '(?m)^(\s*UmdfLibraryVersion\s*=\s*)[\d\.]+',
        { param($m) $m.Groups[1].Value + $umdfFull }
    )
    if ($newText -ne $infText) {
        [System.IO.File]::WriteAllText(
            $infSrc, $newText, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "  INF     : UmdfLibraryVersion -> $umdfFull（已同步）"
    } else {
        Write-Host "  INF     : UmdfLibraryVersion 已是 $umdfFull"
    }
}

# ---------- 签名 ----------
if (-not $NoSign) {
    $pfx = Join-Path $Root "ScreenLinkVhfUmdf.pfx"
    if (-not (Test-Path $pfx)) {
        Write-Warning "没有 $pfx，跳过签名（装不上：test 模式也要签名）"
    } else {
        $signtool = Get-ChildItem "$KitsRoot\bin" -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
                    Where-Object { $_.FullName -match "x64" } | Select-Object -First 1
        if (-not $signtool) { Write-Warning "找不到 signtool.exe，跳过签名" }
        else {
            Write-Host "== 签名 =="
            & $signtool.FullName sign /fd sha256 /f $pfx /p screenlink /a $dll 2>&1 |
                ForEach-Object { "  $_" }
            if ($LASTEXITCODE -ne 0) { throw "签名失败" }
        }
    }
}

Write-Host "== 完成 =="
Write-Host "下一步："
Write-Host "  1) inf2cat 生成 .cat（要在装驱动的机器上做）："
Write-Host "     inf2cat.exe /driver:out /os:10_X64,10_X86,12_X64,12_X86 ScreenLinkVhfUmdf.inf"
Write-Host "  2) devcon.exe install ScreenLinkVhfUmdf.inf Root\ScreenLinkVhf"
